using System.Text.RegularExpressions;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Numbering;
using ErpWeb.Core.Planning;
using ErpWeb.Core.Production;
using ErpWeb.Core.Sales;
using ErpWeb.Core.Services;
using ErpWeb.Core.Settings;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Planning;
using ErpWeb.Model.Entities.Production;
using ErpWeb.Model.Entities.Sales;
using ErpWeb.Model.Entities.StockLedger;
using ErpWeb.Tests.Infrastructure.Fakes;
using ErpWeb.Tests.Infrastructure.Helpers;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Moq;

namespace ErpWeb.Tests.Planning.Transaction;

[Trait(TestCategories.Name, TestCategories.Planning)]
public sealed class MachineScheduleMultiSlotTests
{
    private static bool RequireSqlServer =>
        string.Equals(Environment.GetEnvironmentVariable("ERPWEB_REQUIRE_SQLSERVER_TESTS"), "1", StringComparison.Ordinal);

    private static string? ResolveScratchConnectionString()
    {
        var config = new ConfigurationBuilder()
            .AddJsonFile("appsettings.json", optional: true)
            .AddJsonFile("../ErpWeb/appsettings.json", optional: true)
            .AddEnvironmentVariables()
            .Build();
        var cs = config.GetConnectionString("SqlServerTestConnection");
        if (string.IsNullOrWhiteSpace(cs))
            return null;

        var database = new SqlConnectionStringBuilder(cs).InitialCatalog;
        return database.Contains("test", StringComparison.OrdinalIgnoreCase) ? cs : null;
    }

    // -------------------------------------------------------------------------
    // Test 1: Canonical W01/W02 single-request multi-slot + lunch unbooked
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Canonical_W01_W02_multi_slot_pins_04_and_06_Nov_and_reflows_W01_around_them_with_lunch_unbooked()
    {
        await using var fixture = await MultiSlotFixture.CreateAsync();
        // 10 min per unit (600s cycle, 1 unit/cycle) => 48 units per 480-min day (08:00-12:00 + 13:00-17:00)
        // W01: 7 working days (02..06, 09..10 Nov 2026) = 336 units
        var w01 = await fixture.SeedWorkOrderAsync(
            workOrderNo: "W01",
            plannedQty: 336m,
            cycleSeconds: 600m,
            start: new DateTime(2026, 11, 2, 8, 0, 0),
            completion: new DateTime(2026, 11, 10, 17, 0, 0));
        // W02: 8 working days (11..13, 16..20 Nov 2026) = 384 units
        var w02 = await fixture.SeedWorkOrderAsync(
            workOrderNo: "W02",
            plannedQty: 384m,
            cycleSeconds: 600m,
            start: new DateTime(2026, 11, 11, 8, 0, 0),
            completion: new DateTime(2026, 11, 20, 17, 0, 0));
        await fixture.BackfillSegmentsAsync();

        var service = fixture.CreateAdvancedService();
        var pin04 = Guid.NewGuid();
        var pin06 = Guid.NewGuid();
        var request = new MachineScheduleMultiSlotRequest
        {
            WorkOrderId = w02.WorkOrderId,
            OperationId = w02.OperationId,
            WorkOrderMachineId = w02.MachineId,
            MachineCode = "MC1",
            ExpectedWorkOrderScheduleRevision = 0,
            ExpectedWorkOrderRowVersion = w02.OrderRowVersion,
            ExpectedMachineScheduleRevision = 0,
            ExpectedMachineRowVersion = w02.MachineRowVersion,
            IncludeRestartSetup = false,
            Reason = "Customer priority split across 04 Nov and 06 Nov",
            Slots =
            [
                new MachineScheduleMultiSlotInput
                {
                    PinSlotKey = pin04,
                    RequestedStart = new DateTime(2026, 11, 4, 8, 0, 0),
                    RequestedEnd = new DateTime(2026, 11, 4, 17, 0, 0),
                    Mode = MachineScheduleMultiSlotMode.FillWindow
                },
                new MachineScheduleMultiSlotInput
                {
                    PinSlotKey = pin06,
                    RequestedStart = new DateTime(2026, 11, 6, 8, 0, 0),
                    RequestedEnd = new DateTime(2026, 11, 6, 17, 0, 0),
                    Mode = MachineScheduleMultiSlotMode.FillWindow
                }
            ]
        };

        var preview = await service.PreviewMultiSlotAsync(request);
        Assert.True(preview.Succeeded, preview.Message);
        Assert.NotNull(preview.Data);
        Assert.True(preview.Data!.CanCommit, string.Join(" | ", preview.Data.Blockers));
        Assert.Equal(384m, preview.Data.TargetRequiredQty);
        Assert.Equal(96m, preview.Data.TotalPinnedQty);
        Assert.Equal(288m, preview.Data.ElasticRemainderQty);
        Assert.Equal(2, preview.Data.Slots.Count);
        Assert.All(preview.Data.Slots, s => Assert.Equal(48m, s.PlannedOutputQty));

        var commit = await service.CommitMultiSlotAsync(request with { PreviewToken = preview.Data.PreviewToken });
        Assert.True(commit.Succeeded, commit.Message);
        Assert.Equal(2, commit.Data!.PinnedSlotCount);

        await using var db = fixture.Factory.CreateDbContext();
        var w02Segments = await fixture.GetCurrentSegmentsAsync(w02.MachineId);
        var w01Segments = await fixture.GetCurrentSegmentsAsync(w01.MachineId);
        var allAllocations = await db.ProductionMachineScheduleAllocations
            .Where(a => a.MachineCode == "MC1")
            .OrderBy(a => a.StartDateTime)
            .ToListAsync();

        // Quantity reconciliation exact for both WOs
        Assert.Equal(384m, w02Segments.Sum(s => s.PlannedOutputQty));
        Assert.Equal(336m, w01Segments.Sum(s => s.PlannedOutputQty));

        // W02 pinned segments on 04 Nov and 06 Nov; no W02 fragments on 05 Nov
        var pinnedW02 = w02Segments.Where(s => s.PinPolicy == ProductionMachineSchedulePinPolicies.UserWindow).ToList();
        Assert.Equal(2, pinnedW02.Count);
        Assert.Equal(pin04, pinnedW02[0].PinSlotKey);
        Assert.Equal(new DateTime(2026, 11, 4, 8, 0, 0), pinnedW02[0].PlannedStartDateTime);
        Assert.Equal(new DateTime(2026, 11, 4, 17, 0, 0), pinnedW02[0].PlannedCompletionDateTime);
        Assert.Equal(pin06, pinnedW02[1].PinSlotKey);
        Assert.Equal(new DateTime(2026, 11, 6, 8, 0, 0), pinnedW02[1].PlannedStartDateTime);
        Assert.Equal(new DateTime(2026, 11, 6, 17, 0, 0), pinnedW02[1].PlannedCompletionDateTime);

        var w02Allocs = allAllocations.Where(a => a.WorkOrderMachineId == w02.MachineId).ToList();
        Assert.DoesNotContain(w02Allocs, a => a.StartDateTime.Date == new DateTime(2026, 11, 5));

        // W01 occupies 02-03 Nov, 05 Nov, and 09-12 Nov
        var w01Dates = allAllocations
            .Where(a => a.WorkOrderMachineId == w01.MachineId)
            .Select(a => a.StartDateTime.Date)
            .Distinct()
            .OrderBy(d => d)
            .ToList();
        Assert.Equal(
        [
            new DateTime(2026, 11, 2),
            new DateTime(2026, 11, 3),
            new DateTime(2026, 11, 5),
            new DateTime(2026, 11, 9),
            new DateTime(2026, 11, 10),
            new DateTime(2026, 11, 11),
            new DateTime(2026, 11, 12)
        ], w01Dates);

        // Zero allocations during lunch break (12:00-13:00) and zero overlaps across MC1
        Assert.All(allAllocations, a =>
        {
            var lunchStart = a.StartDateTime.Date.AddHours(12);
            var lunchEnd = a.StartDateTime.Date.AddHours(13);
            Assert.False(a.StartDateTime < lunchEnd && a.EndDateTime > lunchStart,
                $"Allocation {a.StartDateTime:yyyy-MM-dd HH:mm}-{a.EndDateTime:HH:mm} overlapped lunch break.");
        });
        for (var i = 1; i < allAllocations.Count; i++)
        {
            Assert.True(allAllocations[i - 1].EndDateTime <= allAllocations[i].StartDateTime,
                $"Overlap detected between {allAllocations[i - 1].StartDateTime}-{allAllocations[i - 1].EndDateTime} and {allAllocations[i].StartDateTime}-{allAllocations[i].EndDateTime}.");
        }

        // Audit event recorded
        Assert.Contains(await db.ProductionAuditEvents.ToListAsync(),
            e => e.WorkOrderId == w02.WorkOrderId && e.EventType == ProductionAuditEventTypes.ScheduleMultiSlotPlanned);
    }

    [Fact]
    public async Task Unexecuted_released_operation_with_zero_operation_RemainingQty_plans_using_PlannedOutputQty()
    {
        await using var fixture = await MultiSlotFixture.CreateAsync();
        var w02 = await fixture.SeedWorkOrderAsync(
            "W-REAL-REL", plannedQty: 96m, cycleSeconds: 600m,
            start: new DateTime(2026, 11, 2, 8, 0, 0),
            completion: new DateTime(2026, 11, 3, 17, 0, 0));
        // Mirror real ERPWeb released WO rows where Operation.RemainingQty stays 0 until first DP posting
        await using (var db = fixture.Factory.CreateDbContext())
        {
            var op = await db.ProductionWorkOrderOperations.SingleAsync(x => x.Uid == w02.OperationId);
            op.RemainingQty = 0m;
            await db.SaveChangesAsync();
        }
        await fixture.BackfillSegmentsAsync();

        var service = fixture.CreateAdvancedService();
        var req = await fixture.BuildRequestAsync(w02.WorkOrderId, w02.OperationId, w02.MachineId,
            slots:
            [
                new MachineScheduleMultiSlotInput
                {
                    PinSlotKey = Guid.NewGuid(),
                    RequestedStart = new DateTime(2026, 11, 4, 8, 0, 0),
                    RequestedEnd = new DateTime(2026, 11, 4, 17, 0, 0),
                    Mode = MachineScheduleMultiSlotMode.FillWindow
                }
            ],
            includeRestartSetup: false);

        var preview = await service.PreviewMultiSlotAsync(req);
        Assert.True(preview.Succeeded, preview.Message);
        Assert.True(preview.Data!.CanCommit, string.Join(" | ", preview.Data.Blockers));
        Assert.Equal(96m, preview.Data.TargetRequiredQty);
        Assert.Equal(48m, preview.Data.TotalPinnedQty);
        Assert.Equal(48m, preview.Data.ElasticRemainderQty);
    }

    // -------------------------------------------------------------------------
    // Tests 2, 3, 4: Sequential pin add, edit-second-only immutability, unpin & coalesce
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Sequential_pin_add_edit_second_only_and_unpin_preserve_first_pin_and_coalesce_W01()
    {
        await using var fixture = await MultiSlotFixture.CreateAsync();
        var w01 = await fixture.SeedWorkOrderAsync(
            "W01", plannedQty: 144m, cycleSeconds: 600m,
            start: new DateTime(2026, 11, 2, 8, 0, 0),
            completion: new DateTime(2026, 11, 4, 17, 0, 0)); // 3 days: 02, 03, 04 Nov
        var w02 = await fixture.SeedWorkOrderAsync(
            "W02", plannedQty: 144m, cycleSeconds: 600m,
            start: new DateTime(2026, 11, 5, 8, 0, 0),
            completion: new DateTime(2026, 11, 9, 17, 0, 0)); // 3 days: 05, 06, 09 Nov
        await fixture.BackfillSegmentsAsync();

        var service = fixture.CreateAdvancedService();
        var pin1 = Guid.NewGuid();
        var pin2 = Guid.NewGuid();

        // Step 1: Pin 03 Nov only
        var req1 = await fixture.BuildRequestAsync(w02.WorkOrderId, w02.OperationId, w02.MachineId,
            slots:
            [
                new MachineScheduleMultiSlotInput
                {
                    PinSlotKey = pin1,
                    RequestedStart = new DateTime(2026, 11, 3, 8, 0, 0),
                    RequestedEnd = new DateTime(2026, 11, 3, 17, 0, 0),
                    Mode = MachineScheduleMultiSlotMode.FillWindow
                }
            ],
            includeRestartSetup: false);
        var p1 = await service.PreviewMultiSlotAsync(req1);
        Assert.True(p1.Succeeded && p1.Data!.CanCommit, string.Join(" | ", p1.Data?.Blockers ?? [p1.Message ?? ""]));
        var c1 = await service.CommitMultiSlotAsync(req1 with { PreviewToken = p1.Data.PreviewToken });
        Assert.True(c1.Succeeded, c1.Message);

        var pin1Before = await fixture.GetCurrentSegmentByPinKeyAsync(w02.MachineId, pin1);
        var pin1AllocsBefore = await fixture.GetSegmentAllocationsAsync(pin1Before.Uid);

        // Step 2: Add second pin on 05 Nov without touching pin1 (preserved implicitly)
        var req2 = await fixture.BuildRequestAsync(w02.WorkOrderId, w02.OperationId, w02.MachineId,
            slots:
            [
                new MachineScheduleMultiSlotInput
                {
                    PinSlotKey = pin2,
                    RequestedStart = new DateTime(2026, 11, 5, 8, 0, 0),
                    RequestedEnd = new DateTime(2026, 11, 5, 17, 0, 0),
                    Mode = MachineScheduleMultiSlotMode.FillWindow
                }
            ],
            includeRestartSetup: false);
        var p2 = await service.PreviewMultiSlotAsync(req2);
        Assert.True(p2.Succeeded && p2.Data!.CanCommit, string.Join(" | ", p2.Data?.Blockers ?? [p2.Message ?? ""]));
        var c2 = await service.CommitMultiSlotAsync(req2 with { PreviewToken = p2.Data.PreviewToken });
        Assert.True(c2.Succeeded, c2.Message);

        var pin1AfterAdd = await fixture.GetCurrentSegmentByPinKeyAsync(w02.MachineId, pin1);
        var pin1AllocsAfterAdd = await fixture.GetSegmentAllocationsAsync(pin1AfterAdd.Uid);
        Assert.Equal(pin1Before.PlannedStartDateTime, pin1AfterAdd.PlannedStartDateTime);
        Assert.Equal(pin1Before.PlannedCompletionDateTime, pin1AfterAdd.PlannedCompletionDateTime);
        Assert.Equal(pin1Before.PlannedOutputQty, pin1AfterAdd.PlannedOutputQty);
        Assert.Equal(
            pin1AllocsBefore.Select(x => (x.StartDateTime, x.EndDateTime)).ToList(),
            pin1AllocsAfterAdd.Select(x => (x.StartDateTime, x.EndDateTime)).ToList());

        // Step 3: Edit only pin2 to TargetQty = 20 (leaves unused window capacity free!)
        var req3 = await fixture.BuildRequestAsync(w02.WorkOrderId, w02.OperationId, w02.MachineId,
            slots:
            [
                new MachineScheduleMultiSlotInput
                {
                    PinSlotKey = pin2,
                    RequestedStart = new DateTime(2026, 11, 5, 8, 0, 0),
                    RequestedEnd = new DateTime(2026, 11, 5, 17, 0, 0),
                    Mode = MachineScheduleMultiSlotMode.TargetQty,
                    TargetQty = 20m
                }
            ],
            includeRestartSetup: false);
        var p3 = await service.PreviewMultiSlotAsync(req3);
        Assert.True(p3.Succeeded && p3.Data!.CanCommit, string.Join(" | ", p3.Data?.Blockers ?? [p3.Message ?? ""]));
        var c3 = await service.CommitMultiSlotAsync(req3 with { PreviewToken = p3.Data.PreviewToken });
        Assert.True(c3.Succeeded, c3.Message);

        var pin1AfterEdit = await fixture.GetCurrentSegmentByPinKeyAsync(w02.MachineId, pin1);
        var pin2AfterEdit = await fixture.GetCurrentSegmentByPinKeyAsync(w02.MachineId, pin2);
        Assert.Equal(pin1Before.PlannedOutputQty, pin1AfterEdit.PlannedOutputQty);
        Assert.Equal(20m, pin2AfterEdit.PlannedOutputQty);
        Assert.Equal(new DateTime(2026, 11, 5, 11, 20, 0), pin2AfterEdit.PlannedCompletionDateTime);

        // Step 4: Unpin both pin1 and pin2 -> W02 returns to AUTO and W01 coalesces onto 02..04 Nov
        var req4 = await fixture.BuildRequestAsync(w02.WorkOrderId, w02.OperationId, w02.MachineId,
            slots: [],
            removePinSlotKeys: [pin1, pin2],
            includeRestartSetup: false);
        var p4 = await service.PreviewMultiSlotAsync(req4);
        Assert.True(p4.Succeeded && p4.Data!.CanCommit, string.Join(" | ", p4.Data?.Blockers ?? [p4.Message ?? ""]));
        var c4 = await service.CommitMultiSlotAsync(req4 with { PreviewToken = p4.Data.PreviewToken });
        Assert.True(c4.Succeeded, c4.Message);

        var w02Final = await fixture.GetCurrentSegmentsAsync(w02.MachineId);
        var w01Final = await fixture.GetCurrentSegmentsAsync(w01.MachineId);
        Assert.All(w02Final, s => Assert.Equal(ProductionMachineSchedulePinPolicies.Auto, s.PinPolicy));
        Assert.Single(w01Final);
        Assert.Equal(new DateTime(2026, 11, 2, 8, 0, 0), w01Final[0].PlannedStartDateTime);
        Assert.Equal(new DateTime(2026, 11, 4, 17, 0, 0), w01Final[0].PlannedCompletionDateTime);
    }

    // -------------------------------------------------------------------------
    // Tests 5 & 6: TargetQty over-capacity hard-reject & TargetProductiveMinutes
    // -------------------------------------------------------------------------
    [Fact]
    public async Task TargetQty_over_capacity_hard_rejects_and_TargetProductiveMinutes_places_exact_duration()
    {
        await using var fixture = await MultiSlotFixture.CreateAsync();
        var w02 = await fixture.SeedWorkOrderAsync(
            "W02", plannedQty: 100m, cycleSeconds: 600m,
            start: new DateTime(2026, 11, 2, 8, 0, 0),
            completion: new DateTime(2026, 11, 4, 9, 40, 0));
        await fixture.BackfillSegmentsAsync();

        var service = fixture.CreateAdvancedService();
        // Max in 04 Nov 08:00-17:00 is 48 units; ask for 50 -> hard reject with feasible qty = 48
        var overReq = await fixture.BuildRequestAsync(w02.WorkOrderId, w02.OperationId, w02.MachineId,
            slots:
            [
                new MachineScheduleMultiSlotInput
                {
                    PinSlotKey = Guid.NewGuid(),
                    RequestedStart = new DateTime(2026, 11, 4, 8, 0, 0),
                    RequestedEnd = new DateTime(2026, 11, 4, 17, 0, 0),
                    Mode = MachineScheduleMultiSlotMode.TargetQty,
                    TargetQty = 50m
                }
            ],
            includeRestartSetup: false);
        var overPreview = await service.PreviewMultiSlotAsync(overReq);
        Assert.True(overPreview.Succeeded);
        Assert.False(overPreview.Data!.CanCommit);
        Assert.Contains(overPreview.Data.Blockers, b => b.Contains("48", StringComparison.Ordinal));

        // TargetProductiveMinutes = 180 min -> 18 units (08:00-11:00)
        var minReq = await fixture.BuildRequestAsync(w02.WorkOrderId, w02.OperationId, w02.MachineId,
            slots:
            [
                new MachineScheduleMultiSlotInput
                {
                    PinSlotKey = Guid.NewGuid(),
                    RequestedStart = new DateTime(2026, 11, 4, 8, 0, 0),
                    RequestedEnd = new DateTime(2026, 11, 4, 17, 0, 0),
                    Mode = MachineScheduleMultiSlotMode.TargetProductiveMinutes,
                    TargetProductiveMinutes = 180m
                }
            ],
            includeRestartSetup: false);
        var minPreview = await service.PreviewMultiSlotAsync(minReq);
        Assert.True(minPreview.Succeeded && minPreview.Data!.CanCommit, string.Join(" | ", minPreview.Data?.Blockers ?? []));
        var slot = Assert.Single(minPreview.Data.Slots);
        Assert.Equal(18m, slot.PlannedOutputQty);
        Assert.Equal(new DateTime(2026, 11, 4, 11, 0, 0), slot.EffectiveEnd);
    }

    // -------------------------------------------------------------------------
    // Test 7: Alternate UOM (BOX -> PCS), discrete cycle ceiling, setup & cross-lunch cycle
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Alternate_UOM_discrete_cycle_ceiling_setup_and_pausable_cross_lunch_cycle_match_canonical_math()
    {
        await using var fixture = await MultiSlotFixture.CreateAsync();
        await fixture.SeedUomConversionAsync("OP10", "BOX", "PCS", 12m);
        // 1 BOX = 12 PCS; OutputPerCycle = 5 PCS -> 1 BOX takes ceil(12/5) = 3 cycles.
        // CycleSeconds = 1800s (30 min/cycle) => 3 cycles = 90 min run + 30 min setup = 120 min total.
        // Starting at 11:00 -> 11:00-12:00 (60 min: 30 setup + 30 run = 1 cycle), pauses 12:00-13:00 lunch,
        // resumes 13:00-14:00 (60 min: 2 cycles) -> completes at 14:00!
        var wo = await fixture.SeedWorkOrderAsync(
            "W-BOX",
            productCode: "FG-BOX",
            outputUom: "BOX",
            outputPerCycle: 5m,
            outputPerCycleUom: "PCS",
            plannedQty: 3m,
            cycleSeconds: 1800m,
            setupMinutes: 30m,
            start: new DateTime(2026, 11, 2, 8, 0, 0),
            completion: new DateTime(2026, 11, 2, 16, 30, 0));
        await fixture.BackfillSegmentsAsync();

        var service = fixture.CreateAdvancedService();
        var req = await fixture.BuildRequestAsync(wo.WorkOrderId, wo.OperationId, wo.MachineId,
            slots:
            [
                new MachineScheduleMultiSlotInput
                {
                    PinSlotKey = Guid.NewGuid(),
                    RequestedStart = new DateTime(2026, 11, 4, 11, 0, 0),
                    RequestedEnd = new DateTime(2026, 11, 4, 15, 0, 0),
                    Mode = MachineScheduleMultiSlotMode.TargetQty,
                    TargetQty = 1m // 1 BOX
                }
            ],
            includeRestartSetup: true);

        var preview = await service.PreviewMultiSlotAsync(req);
        Assert.True(preview.Succeeded && preview.Data!.CanCommit, string.Join(" | ", preview.Data?.Blockers ?? []));
        var slot = Assert.Single(preview.Data.Slots);
        Assert.Equal(1m, slot.PlannedOutputQty);
        Assert.Equal(3m, slot.CycleCount);
        Assert.Equal(new DateTime(2026, 11, 4, 11, 0, 0), slot.EffectiveStart);
        Assert.Equal(new DateTime(2026, 11, 4, 14, 0, 0), slot.EffectiveEnd);
    }

    // -------------------------------------------------------------------------
    // Test 8: Pinned W03 collision & minimal blast radius on untouched W04
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Pinned_W03_is_immutable_collision_blocks_and_untouched_W04_has_zero_mutation()
    {
        await using var fixture = await MultiSlotFixture.CreateAsync();
        var w01 = await fixture.SeedWorkOrderAsync("W01", 96m, 600m,
            new DateTime(2026, 11, 2, 8, 0, 0), new DateTime(2026, 11, 3, 17, 0, 0)); // 02-03 Nov
        var w03 = await fixture.SeedWorkOrderAsync("W03", 24m, 600m,
            new DateTime(2026, 11, 4, 8, 0, 0), new DateTime(2026, 11, 4, 12, 0, 0)); // 04 Nov AM
        var w02 = await fixture.SeedWorkOrderAsync("W02", 48m, 600m,
            new DateTime(2026, 11, 5, 8, 0, 0), new DateTime(2026, 11, 5, 17, 0, 0)); // 05 Nov
        var w04 = await fixture.SeedWorkOrderAsync("W04", 48m, 600m,
            new DateTime(2026, 11, 25, 8, 0, 0), new DateTime(2026, 11, 25, 17, 0, 0)); // untouched far later
        await fixture.BackfillSegmentsAsync();

        var service = fixture.CreateAdvancedService();

        // Pin W03 on 04 Nov 08:00-12:00 first
        var pinW03Req = await fixture.BuildRequestAsync(w03.WorkOrderId, w03.OperationId, w03.MachineId,
            slots:
            [
                new MachineScheduleMultiSlotInput
                {
                    PinSlotKey = Guid.NewGuid(),
                    RequestedStart = new DateTime(2026, 11, 4, 8, 0, 0),
                    RequestedEnd = new DateTime(2026, 11, 4, 12, 0, 0),
                    Mode = MachineScheduleMultiSlotMode.FillWindow
                }
            ],
            includeRestartSetup: false);
        var pW03 = await service.PreviewMultiSlotAsync(pinW03Req);
        Assert.True(pW03.Succeeded && pW03.Data!.CanCommit, string.Join(" | ", pW03.Data?.Blockers ?? []));
        Assert.True((await service.CommitMultiSlotAsync(pinW03Req with { PreviewToken = pW03.Data.PreviewToken })).Succeeded);

        // Attempt to pin W02 overlapping W03 on 04 Nov 08:00-12:00 -> blocked!
        var collideReq = await fixture.BuildRequestAsync(w02.WorkOrderId, w02.OperationId, w02.MachineId,
            slots:
            [
                new MachineScheduleMultiSlotInput
                {
                    PinSlotKey = Guid.NewGuid(),
                    RequestedStart = new DateTime(2026, 11, 4, 8, 0, 0),
                    RequestedEnd = new DateTime(2026, 11, 4, 12, 0, 0),
                    Mode = MachineScheduleMultiSlotMode.FillWindow
                }
            ],
            includeRestartSetup: false);
        var collidePreview = await service.PreviewMultiSlotAsync(collideReq);
        Assert.True(collidePreview.Succeeded);
        Assert.False(collidePreview.Data!.CanCommit);

        // Now pin W02 on 03 Nov 08:00-17:00 -> displaces W01 around pinned W03, leaves W03 and W04 untouched!
        var okReq = await fixture.BuildRequestAsync(w02.WorkOrderId, w02.OperationId, w02.MachineId,
            slots:
            [
                new MachineScheduleMultiSlotInput
                {
                    PinSlotKey = Guid.NewGuid(),
                    RequestedStart = new DateTime(2026, 11, 3, 8, 0, 0),
                    RequestedEnd = new DateTime(2026, 11, 3, 17, 0, 0),
                    Mode = MachineScheduleMultiSlotMode.FillWindow
                }
            ],
            includeRestartSetup: false);
        var okPreview = await service.PreviewMultiSlotAsync(okReq);
        Assert.True(okPreview.Succeeded && okPreview.Data!.CanCommit, string.Join(" | ", okPreview.Data?.Blockers ?? []));
        Assert.True((await service.CommitMultiSlotAsync(okReq with { PreviewToken = okPreview.Data.PreviewToken })).Succeeded);

        await using var db = fixture.Factory.CreateDbContext();
        var w03After = await db.ProductionWorkOrders.SingleAsync(x => x.Uid == w03.WorkOrderId);
        var w04After = await db.ProductionWorkOrders.SingleAsync(x => x.Uid == w04.WorkOrderId);
        Assert.Equal(1, w03After.ScheduleRevision); // unchanged since its own pin commit
        Assert.Equal(0, w04After.ScheduleRevision); // minimal blast radius: W04 completely untouched
        Assert.Equal(new DateTime(2026, 11, 25, 8, 0, 0), w04After.PlannedStartDateTime);
    }

    // -------------------------------------------------------------------------
    // Tests 9 & 10: Fixed downstream Machine B dependency (C1/H14), parallel ops,
    // INTERNAL_ROUTE_WIP producer link, and DR advisory warning-only
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Fixed_downstream_dependency_blocks_parallel_ops_allowed_and_DR_tardiness_is_advisory_only()
    {
        await using var fixture = await MultiSlotFixture.CreateAsync();
        // Multi-op WO: Op10 (MC1, 02 Nov 08:00-12:00) -> Op20 (MC2, 03 Nov 08:00-12:00)
        // Plus parallel sibling Op10B (Stage 10, ProcessSeq 10 on MC3, 02 Nov 08:00-12:00)
        var multiOp = await fixture.SeedTwoStageWorkOrderWithParallelAndDrAsync(
            workOrderNo: "W-DEP",
            drRequiredDate: new DateTime(2026, 11, 3));
        await fixture.BackfillSegmentsAsync();

        var service = fixture.CreateAdvancedService();

        // Moving Op10 onto 04 Nov violates fixed Op20 on MC2 (03 Nov 08:00) -> BLOCKED!
        var violateReq = await fixture.BuildRequestAsync(multiOp.WorkOrderId, multiOp.Op10Id, multiOp.Op10MachineId,
            slots:
            [
                new MachineScheduleMultiSlotInput
                {
                    PinSlotKey = Guid.NewGuid(),
                    RequestedStart = new DateTime(2026, 11, 4, 8, 0, 0),
                    RequestedEnd = new DateTime(2026, 11, 4, 12, 0, 0),
                    Mode = MachineScheduleMultiSlotMode.FillWindow
                }
            ],
            includeRestartSetup: false);
        var violatePreview = await service.PreviewMultiSlotAsync(violateReq);
        Assert.True(violatePreview.Succeeded);
        Assert.False(violatePreview.Data!.CanCommit);
        Assert.Contains(violatePreview.Data.Blockers, b => b.Contains("OP20", StringComparison.OrdinalIgnoreCase));

        // Moving Op10 to 02 Nov 13:00-17:00 is AFTER parallel Op10B (08:00-12:00, same Stage/ProcessSeq)
        // and STILL BEFORE Op20 (03 Nov 08:00) -> ALLOWED!
        var validParallelReq = await fixture.BuildRequestAsync(multiOp.WorkOrderId, multiOp.Op10Id, multiOp.Op10MachineId,
            slots:
            [
                new MachineScheduleMultiSlotInput
                {
                    PinSlotKey = Guid.NewGuid(),
                    RequestedStart = new DateTime(2026, 11, 2, 13, 0, 0),
                    RequestedEnd = new DateTime(2026, 11, 2, 17, 0, 0),
                    Mode = MachineScheduleMultiSlotMode.FillWindow
                }
            ],
            includeRestartSetup: false);
        var validParallelPreview = await service.PreviewMultiSlotAsync(validParallelReq);
        Assert.True(validParallelPreview.Succeeded && validParallelPreview.Data!.CanCommit,
            string.Join(" | ", validParallelPreview.Data?.Blockers ?? []));

        // Single-op WO with DR required date = 03 Nov; pinning onto 05 Nov completes late vs DR -> advisory warning ONLY, CanCommit == true
        var lateDrWo = await fixture.SeedWorkOrderAsync("W-DR-LATE", 24m, 600m,
            new DateTime(2026, 11, 2, 8, 0, 0), new DateTime(2026, 11, 2, 12, 0, 0),
            drRequiredDate: new DateTime(2026, 11, 3));
        await fixture.BackfillSegmentsAsync();

        var lateReq = await fixture.BuildRequestAsync(lateDrWo.WorkOrderId, lateDrWo.OperationId, lateDrWo.MachineId,
            slots:
            [
                new MachineScheduleMultiSlotInput
                {
                    PinSlotKey = Guid.NewGuid(),
                    RequestedStart = new DateTime(2026, 11, 5, 8, 0, 0),
                    RequestedEnd = new DateTime(2026, 11, 5, 12, 0, 0),
                    Mode = MachineScheduleMultiSlotMode.FillWindow
                }
            ],
            includeRestartSetup: false);
        var latePreview = await service.PreviewMultiSlotAsync(lateReq);
        Assert.True(latePreview.Succeeded && latePreview.Data!.CanCommit, string.Join(" | ", latePreview.Data?.Blockers ?? []));
        Assert.Contains(latePreview.Data.Warnings, w => w.Contains("DR", StringComparison.OrdinalIgnoreCase));
    }

    // -------------------------------------------------------------------------
    // Test 11: External-branch reservation (no tenant leak) & capacity evidence fail-closed (H9)
    // -------------------------------------------------------------------------
    [Fact]
    public async Task External_branch_capacity_blocks_without_identity_leak_and_unverified_capacity_fails_closed()
    {
        await using var fixture = await MultiSlotFixture.CreateAsync();
        var w02 = await fixture.SeedWorkOrderAsync("W02", 24m, 600m,
            new DateTime(2026, 11, 2, 8, 0, 0), new DateTime(2026, 11, 2, 12, 0, 0));
        await fixture.BackfillSegmentsAsync();

        // Seed another branch's allocation on MC1 on 04 Nov 08:00-12:00
        await fixture.SeedExternalBranchAllocationAsync("BR-SECRET", "WO-SECRET-999",
            new DateTime(2026, 11, 4, 8, 0, 0), new DateTime(2026, 11, 4, 12, 0, 0));

        var service = fixture.CreateAdvancedService();
        var extReq = await fixture.BuildRequestAsync(w02.WorkOrderId, w02.OperationId, w02.MachineId,
            slots:
            [
                new MachineScheduleMultiSlotInput
                {
                    PinSlotKey = Guid.NewGuid(),
                    RequestedStart = new DateTime(2026, 11, 4, 8, 0, 0),
                    RequestedEnd = new DateTime(2026, 11, 4, 12, 0, 0),
                    Mode = MachineScheduleMultiSlotMode.FillWindow
                }
            ],
            includeRestartSetup: false);
        var extPreview = await service.PreviewMultiSlotAsync(extReq);
        Assert.True(extPreview.Succeeded);
        Assert.False(extPreview.Data!.CanCommit);
        Assert.All(extPreview.Data.Blockers, b =>
        {
            Assert.DoesNotContain("WO-SECRET-999", b, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("BR-SECRET", b, StringComparison.OrdinalIgnoreCase);
        });

        // Corrupt an active allocation hash (missing allocation evidence) -> capacity evidence blocker fails closed (H9)
        await using (var db = fixture.Factory.CreateDbContext())
        {
            var woOther = await fixture.SeedWorkOrderAsync("W-NO-ALLOC", 24m, 600m,
                new DateTime(2026, 11, 6, 8, 0, 0), new DateTime(2026, 11, 6, 12, 0, 0),
                skipAllocation: true);
            Assert.True(woOther.WorkOrderId > 0);
        }

        var unverifiedReq = await fixture.BuildRequestAsync(w02.WorkOrderId, w02.OperationId, w02.MachineId,
            slots:
            [
                new MachineScheduleMultiSlotInput
                {
                    PinSlotKey = Guid.NewGuid(),
                    RequestedStart = new DateTime(2026, 11, 5, 8, 0, 0),
                    RequestedEnd = new DateTime(2026, 11, 5, 12, 0, 0),
                    Mode = MachineScheduleMultiSlotMode.FillWindow
                }
            ],
            includeRestartSetup: false);
        var unverifiedPreview = await service.PreviewMultiSlotAsync(unverifiedReq);
        Assert.True(unverifiedPreview.Succeeded);
        Assert.False(unverifiedPreview.Data!.CanCommit);
    }

    // -------------------------------------------------------------------------
    // Test 12: Execution & state fail-closed guards (target & victim)
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Executed_target_executed_victim_backward_and_legacy_snapshot_fail_closed()
    {
        await using var fixture = await MultiSlotFixture.CreateAsync();
        var backward = await fixture.SeedWorkOrderAsync("W-BACK", 24m, 600m,
            new DateTime(2026, 11, 2, 8, 0, 0), new DateTime(2026, 11, 2, 12, 0, 0),
            schedulingDirection: ProductionSchedulingDirections.Backward);
        var legacy = await fixture.SeedWorkOrderAsync("W-LEGACY", 24m, 600m,
            new DateTime(2026, 11, 3, 8, 0, 0), new DateTime(2026, 11, 3, 12, 0, 0),
            isLegacySnapshot: true);
        var executedVictim = await fixture.SeedWorkOrderAsync("W-EXEC-VICTIM", 24m, 600m,
            new DateTime(2026, 11, 4, 8, 0, 0), new DateTime(2026, 11, 4, 12, 0, 0),
            processedQty: 5m);
        var cleanTarget = await fixture.SeedWorkOrderAsync("W-CLEAN", 24m, 600m,
            new DateTime(2026, 11, 5, 8, 0, 0), new DateTime(2026, 11, 5, 12, 0, 0));
        await fixture.BackfillSegmentsAsync();

        var service = fixture.CreateAdvancedService();

        // Backward target blocked
        var rBack = await service.PreviewMultiSlotAsync(await fixture.BuildRequestAsync(
            backward.WorkOrderId, backward.OperationId, backward.MachineId,
            [new MachineScheduleMultiSlotInput { PinSlotKey = Guid.NewGuid(), RequestedStart = new DateTime(2026, 11, 6, 8, 0, 0), RequestedEnd = new DateTime(2026, 11, 6, 12, 0, 0) }]));
        Assert.False(rBack.Data!.CanCommit);

        // Legacy snapshot target blocked
        var rLegacy = await service.PreviewMultiSlotAsync(await fixture.BuildRequestAsync(
            legacy.WorkOrderId, legacy.OperationId, legacy.MachineId,
            [new MachineScheduleMultiSlotInput { PinSlotKey = Guid.NewGuid(), RequestedStart = new DateTime(2026, 11, 6, 8, 0, 0), RequestedEnd = new DateTime(2026, 11, 6, 12, 0, 0) }]));
        Assert.False(rLegacy.Data!.CanCommit);

        // Executed target blocked
        var rExecTarget = await service.PreviewMultiSlotAsync(await fixture.BuildRequestAsync(
            executedVictim.WorkOrderId, executedVictim.OperationId, executedVictim.MachineId,
            [new MachineScheduleMultiSlotInput { PinSlotKey = Guid.NewGuid(), RequestedStart = new DateTime(2026, 11, 6, 8, 0, 0), RequestedEnd = new DateTime(2026, 11, 6, 12, 0, 0) }]));
        Assert.False(rExecTarget.Data!.CanCommit);

        // Clean target trying to displace executed victim on 04 Nov -> blocked!
        var rDisplaceExec = await service.PreviewMultiSlotAsync(await fixture.BuildRequestAsync(
            cleanTarget.WorkOrderId, cleanTarget.OperationId, cleanTarget.MachineId,
            [new MachineScheduleMultiSlotInput { PinSlotKey = Guid.NewGuid(), RequestedStart = new DateTime(2026, 11, 4, 8, 0, 0), RequestedEnd = new DateTime(2026, 11, 4, 12, 0, 0) }]));
        Assert.False(rDisplaceExec.Data!.CanCommit);
    }

    // -------------------------------------------------------------------------
    // Test 13: Complete Writer Compatibility Matrix (Tests 32-36)
    // -------------------------------------------------------------------------
    [Fact]
    public async Task All_legacy_schedule_writers_block_pinned_operations_including_single_segment_original_pin()
    {
        await using var fixture = await MultiSlotFixture.CreateAsync();
        var w01 = await fixture.SeedWorkOrderAsync("W01", 24m, 600m,
            new DateTime(2026, 11, 2, 8, 0, 0), new DateTime(2026, 11, 2, 12, 0, 0));
        var w02 = await fixture.SeedWorkOrderAsync("W02", 24m, 600m,
            new DateTime(2026, 11, 3, 8, 0, 0), new DateTime(2026, 11, 3, 12, 0, 0));
        await fixture.BackfillSegmentsAsync();

        var service = fixture.CreateAdvancedService();
        // Pin W02 on 04 Nov 08:00-12:00
        var pinReq = await fixture.BuildRequestAsync(w02.WorkOrderId, w02.OperationId, w02.MachineId,
            slots:
            [
                new MachineScheduleMultiSlotInput
                {
                    PinSlotKey = Guid.NewGuid(),
                    RequestedStart = new DateTime(2026, 11, 4, 8, 0, 0),
                    RequestedEnd = new DateTime(2026, 11, 4, 12, 0, 0),
                    Mode = MachineScheduleMultiSlotMode.FillWindow
                }
            ],
            includeRestartSetup: false);
        var pinPreview = await service.PreviewMultiSlotAsync(pinReq);
        Assert.True(pinPreview.Succeeded && pinPreview.Data!.CanCommit);
        Assert.True((await service.CommitMultiSlotAsync(pinReq with { PreviewToken = pinPreview.Data.PreviewToken })).Succeeded);

        // Reload W02 revisions
        await using var db = fixture.Factory.CreateDbContext();
        var w02Order = await db.ProductionWorkOrders.AsNoTracking().SingleAsync(x => x.Uid == w02.WorkOrderId);
        var w02Machine = await db.ProductionWorkOrderMachines.AsNoTracking().SingleAsync(x => x.Uid == w02.MachineId);
        var w01Order = await db.ProductionWorkOrders.AsNoTracking().SingleAsync(x => x.Uid == w01.WorkOrderId);
        var w01Machine = await db.ProductionWorkOrderMachines.AsNoTracking().SingleAsync(x => x.Uid == w01.MachineId);

        // 1. Advanced InsertSplit on pinned target -> blocked
        var insertTarget = await service.PreviewInsertAsync(new MachineScheduleAdvancedRequest
        {
            Action = MachineScheduleAdvancedAction.InsertSplit,
            WorkOrderId = w02.WorkOrderId,
            OperationId = w02.OperationId,
            WorkOrderMachineId = w02.MachineId,
            MachineCode = "MC1",
            ExpectedWorkOrderScheduleRevision = w02Order.ScheduleRevision,
            ExpectedWorkOrderRowVersion = w02Order.RowVersion,
            ExpectedMachineScheduleRevision = w02Machine.ScheduleRevision,
            ExpectedMachineRowVersion = w02Machine.RowVersion,
            RequestedStart = new DateTime(2026, 11, 5, 8, 0, 0),
            Reason = "Test insert on pinned target"
        });
        Assert.True(insertTarget.Succeeded, insertTarget.Message);
        Assert.False(insertTarget.Data!.CanCommit);

        // 2. Advanced InsertSplit of unpinned W01 colliding with pinned W02 -> blocked
        var insertVictim = await service.PreviewInsertAsync(new MachineScheduleAdvancedRequest
        {
            Action = MachineScheduleAdvancedAction.InsertSplit,
            WorkOrderId = w01.WorkOrderId,
            OperationId = w01.OperationId,
            WorkOrderMachineId = w01.MachineId,
            MachineCode = "MC1",
            ExpectedWorkOrderScheduleRevision = w01Order.ScheduleRevision,
            ExpectedWorkOrderRowVersion = w01Order.RowVersion,
            ExpectedMachineScheduleRevision = w01Machine.ScheduleRevision,
            ExpectedMachineRowVersion = w01Machine.RowVersion,
            RequestedStart = new DateTime(2026, 11, 4, 8, 0, 0),
            Reason = "Test insert colliding with pinned W02"
        });
        Assert.True(insertVictim.Succeeded, insertVictim.Message);
        Assert.False(insertVictim.Data!.CanCommit);

        // 3. Hold on pinned target -> blocked
        var hold = await service.PreviewHoldAsync(new MachineScheduleAdvancedRequest
        {
            Action = MachineScheduleAdvancedAction.Hold,
            WorkOrderId = w02.WorkOrderId,
            OperationId = w02.OperationId,
            WorkOrderMachineId = w02.MachineId,
            MachineCode = "MC1",
            ExpectedWorkOrderScheduleRevision = w02Order.ScheduleRevision,
            ExpectedWorkOrderRowVersion = w02Order.RowVersion,
            ExpectedMachineScheduleRevision = w02Machine.ScheduleRevision,
            ExpectedMachineRowVersion = w02Machine.RowVersion,
            RequestedStart = new DateTime(2026, 11, 4, 9, 0, 0),
            HoldType = ProductionScheduleHoldTypes.Other,
            Reason = "Test hold on pinned target"
        });
        Assert.True(hold.Succeeded, hold.Message);
        Assert.False(hold.Data!.CanCommit);

        // 4. ReplanRemaining on pinned target -> blocked
        var replan = await service.PreviewReplanRemainingAsync(new MachineScheduleAdvancedRequest
        {
            Action = MachineScheduleAdvancedAction.ReplanRemaining,
            WorkOrderId = w02.WorkOrderId,
            OperationId = w02.OperationId,
            WorkOrderMachineId = w02.MachineId,
            MachineCode = "MC1",
            ExpectedWorkOrderScheduleRevision = w02Order.ScheduleRevision,
            ExpectedWorkOrderRowVersion = w02Order.RowVersion,
            ExpectedMachineScheduleRevision = w02Machine.ScheduleRevision,
            ExpectedMachineRowVersion = w02Machine.RowVersion,
            RequestedStart = new DateTime(2026, 11, 5, 8, 0, 0),
            Reason = "Test replan on pinned target"
        });
        Assert.True(replan.Succeeded, replan.Message);
        Assert.False(replan.Data!.CanCommit);

        // 5. MaintenanceReplan affecting pinned target -> blocked
        var maint = await service.PreviewMaintenanceReplanAsync(new MachineScheduleAdvancedRequest
        {
            Action = MachineScheduleAdvancedAction.MaintenanceReplan,
            WorkOrderId = w02.WorkOrderId,
            OperationId = w02.OperationId,
            WorkOrderMachineId = w02.MachineId,
            MachineCode = "MC1",
            ExpectedWorkOrderScheduleRevision = w02Order.ScheduleRevision,
            ExpectedWorkOrderRowVersion = w02Order.RowVersion,
            ExpectedMachineScheduleRevision = w02Machine.ScheduleRevision,
            ExpectedMachineRowVersion = w02Machine.RowVersion,
            DowntimeStart = new DateTime(2026, 11, 4, 9, 0, 0),
            DowntimeEnd = new DateTime(2026, 11, 4, 11, 0, 0),
            Reason = "Test maintenance on pinned target"
        });
        Assert.True(maint.Succeeded, maint.Message);
        Assert.False(maint.Data!.CanCommit);

        // 6. Simple reschedule service on pinned target (and synthetic 1-segment ORIGINAL pin) -> blocked
        var rescheduler = fixture.CreateRescheduleService();
        var simpleMove = await rescheduler.PreviewRescheduleAsync(new MachineScheduleRescheduleRequest
        {
            WorkOrderId = w02.WorkOrderId,
            OperationId = w02.OperationId,
            WorkOrderMachineId = w02.MachineId,
            MachineCode = "MC1",
            RequestedStart = new DateTime(2026, 11, 5, 8, 0, 0),
            Reason = "Test simple move on pinned target",
            ExpectedWorkOrderScheduleRevision = w02Order.ScheduleRevision,
            ExpectedWorkOrderRowVersion = w02Order.RowVersion,
            ExpectedMachineScheduleRevision = w02Machine.ScheduleRevision,
            ExpectedMachineRowVersion = w02Machine.RowVersion
        });
        Assert.True(simpleMove.Succeeded);
        Assert.False(simpleMove.Data!.CanCommit);
        Assert.Contains(simpleMove.Data.Blockers, b => b.Contains("Plan Slots", StringComparison.OrdinalIgnoreCase));

        // Synthetic 1-segment ORIGINAL row with PinPolicy = USER_WINDOW must ALSO be blocked by simple move
        await using (var synthDb = fixture.Factory.CreateDbContext())
        {
            var currentSetId = await synthDb.ProductionMachineScheduleSegmentSets
                .Where(s => s.WorkOrderMachineId == w01.MachineId && s.IsCurrent)
                .Select(s => s.Uid)
                .SingleAsync();
            var seg = await synthDb.ProductionMachineScheduleSegments
                .Where(s => s.WorkOrderMachineId == w01.MachineId && s.SegmentSetId == currentSetId)
                .SingleAsync();
            seg.SegmentKind = ProductionMachineScheduleSegmentKinds.Original;
            seg.PinPolicy = ProductionMachineSchedulePinPolicies.UserWindow;
            seg.PinSlotKey = Guid.NewGuid();
            seg.RequestedWindowStartDateTime = seg.PlannedStartDateTime;
            seg.RequestedWindowEndDateTime = seg.PlannedCompletionDateTime;
            await synthDb.SaveChangesAsync();
        }
        var synthMove = await rescheduler.PreviewRescheduleAsync(new MachineScheduleRescheduleRequest
        {
            WorkOrderId = w01.WorkOrderId,
            OperationId = w01.OperationId,
            WorkOrderMachineId = w01.MachineId,
            MachineCode = "MC1",
            RequestedStart = new DateTime(2026, 11, 6, 8, 0, 0),
            Reason = "Test synthetic 1-segment ORIGINAL pin",
            ExpectedWorkOrderScheduleRevision = w01Order.ScheduleRevision,
            ExpectedWorkOrderRowVersion = w01Order.RowVersion,
            ExpectedMachineScheduleRevision = w01Machine.ScheduleRevision,
            ExpectedMachineRowVersion = w01Machine.RowVersion
        });
        Assert.True(synthMove.Succeeded);
        Assert.False(synthMove.Data!.CanCommit);

        // 7. Draft mode move on pinned W02 -> blocked
        var planner = fixture.CreatePlannerService();
        var board = await planner.GetBoardAsync(new MachineSchedulePlannerQuery
        {
            WindowStart = new DateTime(2026, 11, 1),
            WindowEnd = new DateTime(2026, 11, 10)
        });
        Assert.True(board.Succeeded);
        var draftMove = await service.PreviewDraftAsync(new MachineScheduleDraftRequest
        {
            BoardBaseFingerprint = board.Data!.BoardFingerprint,
            Commands =
            [
                new MachineScheduleDraftCommand
                {
                    Kind = MachineScheduleDraftCommandKind.Move,
                    WorkOrderId = w02.WorkOrderId,
                    OperationId = w02.OperationId,
                    WorkOrderMachineId = w02.MachineId,
                    MachineCode = "MC1",
                    RequestedStart = new DateTime(2026, 11, 6, 8, 0, 0),
                    Reason = "Draft move on pinned W02"
                }
            ],
            ExpectedVersions =
            [
                new MachineScheduleDraftExpectedVersion
                {
                    WorkOrderId = w02.WorkOrderId,
                    WorkOrderMachineId = w02.MachineId,
                    ExpectedWorkOrderScheduleRevision = w02Order.ScheduleRevision,
                    ExpectedWorkOrderRowVersion = w02Order.RowVersion,
                    ExpectedMachineScheduleRevision = w02Machine.ScheduleRevision,
                    ExpectedMachineRowVersion = w02Machine.RowVersion
                }
            ]
        });
        Assert.True(draftMove.Succeeded);
        Assert.False(draftMove.Data!.CanCommit);

        // 8. ReopenForEditAsync on pinned W02 -> blocked
        var woService = fixture.CreateWorkOrderService();
        var reopen = await woService.ReopenForEditAsync(new ProductionWorkOrderReopenRequest
        {
            WorkOrderNo = w02Order.WorkOrderNo,
            RowVersion = w02Order.RowVersion,
            Reason = "Test reopen on pinned W02"
        });
        Assert.False(reopen.Succeeded);
        Assert.Contains("Plan Slots", reopen.Message ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    // -------------------------------------------------------------------------
    // Test 14: PinSlotKey integrity, stale preview token & double-click idempotency
    // -------------------------------------------------------------------------
    [Fact]
    public async Task PinSlotKey_validation_stale_token_and_double_click_retry_fail_cleanly()
    {
        await using var fixture = await MultiSlotFixture.CreateAsync();
        var w02 = await fixture.SeedWorkOrderAsync("W02", 48m, 600m,
            new DateTime(2026, 11, 2, 8, 0, 0), new DateTime(2026, 11, 2, 17, 0, 0));
        await fixture.BackfillSegmentsAsync();

        var service = fixture.CreateAdvancedService();

        // Empty GUID blocked
        var emptyKey = await service.PreviewMultiSlotAsync(await fixture.BuildRequestAsync(
            w02.WorkOrderId, w02.OperationId, w02.MachineId,
            [new MachineScheduleMultiSlotInput { PinSlotKey = Guid.Empty, RequestedStart = new DateTime(2026, 11, 4, 8, 0, 0), RequestedEnd = new DateTime(2026, 11, 4, 12, 0, 0) }]));
        Assert.False(emptyKey.Succeeded);

        // Duplicate GUID blocked
        var dup = Guid.NewGuid();
        var dupReq = await service.PreviewMultiSlotAsync(await fixture.BuildRequestAsync(
            w02.WorkOrderId, w02.OperationId, w02.MachineId,
            [
                new MachineScheduleMultiSlotInput { PinSlotKey = dup, RequestedStart = new DateTime(2026, 11, 4, 8, 0, 0), RequestedEnd = new DateTime(2026, 11, 4, 12, 0, 0) },
                new MachineScheduleMultiSlotInput { PinSlotKey = dup, RequestedStart = new DateTime(2026, 11, 5, 8, 0, 0), RequestedEnd = new DateTime(2026, 11, 5, 12, 0, 0) }
            ]));
        Assert.False(dupReq.Succeeded);

        // Simultaneous edit + remove of same key blocked
        var bothKey = Guid.NewGuid();
        var bothReq = await service.PreviewMultiSlotAsync(await fixture.BuildRequestAsync(
            w02.WorkOrderId, w02.OperationId, w02.MachineId,
            slots: [new MachineScheduleMultiSlotInput { PinSlotKey = bothKey, RequestedStart = new DateTime(2026, 11, 4, 8, 0, 0), RequestedEnd = new DateTime(2026, 11, 4, 12, 0, 0) }],
            removePinSlotKeys: [bothKey]));
        Assert.False(bothReq.Succeeded);

        // Double-click commit with same token: 1st succeeds, 2nd fails cleanly on revision mismatch
        var validReq = await fixture.BuildRequestAsync(w02.WorkOrderId, w02.OperationId, w02.MachineId,
            slots: [new MachineScheduleMultiSlotInput { PinSlotKey = Guid.NewGuid(), RequestedStart = new DateTime(2026, 11, 4, 8, 0, 0), RequestedEnd = new DateTime(2026, 11, 4, 12, 0, 0) }],
            includeRestartSetup: false);
        var preview = await service.PreviewMultiSlotAsync(validReq);
        Assert.True(preview.Succeeded && preview.Data!.CanCommit);

        var commit1 = await service.CommitMultiSlotAsync(validReq with { PreviewToken = preview.Data.PreviewToken });
        Assert.True(commit1.Succeeded, commit1.Message);

        var commit2 = await service.CommitMultiSlotAsync(validReq with { PreviewToken = preview.Data.PreviewToken });
        Assert.False(commit2.Succeeded);
    }

    // -------------------------------------------------------------------------
    // Test 15: PinSchemaReady gate & rollout flags default false
    // -------------------------------------------------------------------------
    [Fact]
    public async Task PinSchemaReady_false_blocks_multi_slot_and_rollout_flags_default_false()
    {
        // Rollout feature flags MUST default to false
        var plannerFlag = Assert.Single(AppSettingCatalogue.All,
            x => x.Key == AppSettingCatalogue.PlanningKeys.MachineSchedulePlannerWriteEnabled);
        var segmentFlag = Assert.Single(AppSettingCatalogue.All,
            x => x.Key == AppSettingCatalogue.PlanningKeys.MachineScheduleSegmentWriteEnabled);
        Assert.Equal("false", plannerFlag.DefaultValue, ignoreCase: true);
        Assert.Equal("false", segmentFlag.DefaultValue, ignoreCase: true);

        await using var fixture = await MultiSlotFixture.CreateAsync();
        var w02 = await fixture.SeedWorkOrderAsync("W02", 24m, 600m,
            new DateTime(2026, 11, 2, 8, 0, 0), new DateTime(2026, 11, 2, 12, 0, 0));
        await fixture.BackfillSegmentsAsync();

        var service = fixture.CreateAdvancedService(pinSchemaReady: false);
        var req = await fixture.BuildRequestAsync(w02.WorkOrderId, w02.OperationId, w02.MachineId,
            slots: [new MachineScheduleMultiSlotInput { PinSlotKey = Guid.NewGuid(), RequestedStart = new DateTime(2026, 11, 4, 8, 0, 0), RequestedEnd = new DateTime(2026, 11, 4, 12, 0, 0) }]);

        var preview = await service.PreviewMultiSlotAsync(req);
        Assert.True(preview.Succeeded);
        Assert.False(preview.Data!.CanCommit);
        Assert.Contains(preview.Data.Blockers, b => b.Contains("schema", StringComparison.OrdinalIgnoreCase));

        var commit = await service.CommitMultiSlotAsync(req with { PreviewToken = "dummy" });
        Assert.False(commit.Succeeded);
        Assert.Contains("schema", commit.Message ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    // -------------------------------------------------------------------------
    // Test 16: Fault-injection atomic rollback across all set-first persist stages
    // -------------------------------------------------------------------------
    [Theory]
    [InlineData("AfterSupersede")]
    [InlineData("AfterSets")]
    [InlineData("AfterSegments")]
    [InlineData("AfterAllocations")]
    public async Task Fault_injection_mid_commit_rolls_back_atomically_with_zero_partial_mutation(string failStage)
    {
        await using var fixture = await MultiSlotFixture.CreateAsync();
        var w01 = await fixture.SeedWorkOrderAsync("W01", 48m, 600m,
            new DateTime(2026, 11, 2, 8, 0, 0), new DateTime(2026, 11, 2, 17, 0, 0));
        var w02 = await fixture.SeedWorkOrderAsync("W02", 48m, 600m,
            new DateTime(2026, 11, 3, 8, 0, 0), new DateTime(2026, 11, 3, 17, 0, 0));
        await fixture.BackfillSegmentsAsync();

        var service = fixture.CreateAdvancedService();
        var req = await fixture.BuildRequestAsync(w02.WorkOrderId, w02.OperationId, w02.MachineId,
            slots: [new MachineScheduleMultiSlotInput { PinSlotKey = Guid.NewGuid(), RequestedStart = new DateTime(2026, 11, 2, 8, 0, 0), RequestedEnd = new DateTime(2026, 11, 2, 17, 0, 0) }],
            includeRestartSetup: false);
        var preview = await service.PreviewMultiSlotAsync(req);
        Assert.True(preview.Succeeded && preview.Data!.CanCommit);

        // Capture exact before snapshot
        var beforeState = await fixture.CaptureScheduleStateAsync();

        // Inject deterministic failure at stage
        service.OnPersistStageAsync = stage =>
            string.Equals(stage, failStage, StringComparison.Ordinal)
                ? throw new InvalidOperationException($"Injected fault at {stage}")
                : Task.CompletedTask;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CommitMultiSlotAsync(req with { PreviewToken = preview.Data.PreviewToken }));

        // Verify zero partial mutation
        var afterState = await fixture.CaptureScheduleStateAsync();
        Assert.Equal(beforeState, afterState);
    }

    // -------------------------------------------------------------------------
    // Test 17: Cross-module costing/stock/WIP/snapshot zero-mutation invariant
    // -------------------------------------------------------------------------
    [Fact]
    public async Task Multi_slot_commit_never_mutates_costing_stock_layers_materials_or_snapshot()
    {
        await using var fixture = await MultiSlotFixture.CreateAsync();
        var w02 = await fixture.SeedWorkOrderAsync("W-COST-GUARD", 48m, 600m,
            new DateTime(2026, 11, 2, 8, 0, 0), new DateTime(2026, 11, 2, 17, 0, 0));
        await fixture.SeedFrozenMaterialAndCostLayerAsync(w02.OperationId);
        await fixture.BackfillSegmentsAsync();

        await using var beforeDb = fixture.Factory.CreateDbContext();
        var orderBefore = await beforeDb.ProductionWorkOrders.AsNoTracking().SingleAsync(x => x.Uid == w02.WorkOrderId);
        var machineBefore = await beforeDb.ProductionWorkOrderMachines.AsNoTracking().SingleAsync(x => x.Uid == w02.MachineId);
        var materialBefore = await beforeDb.ProductionWorkOrderMaterials.AsNoTracking().SingleAsync(x => x.WorkOrderOperationId == w02.OperationId);
        var costLayerBefore = await beforeDb.StockFifoLayers.AsNoTracking().ToListAsync();

        var service = fixture.CreateAdvancedService();
        var req = await fixture.BuildRequestAsync(w02.WorkOrderId, w02.OperationId, w02.MachineId,
            slots: [new MachineScheduleMultiSlotInput { PinSlotKey = Guid.NewGuid(), RequestedStart = new DateTime(2026, 11, 4, 8, 0, 0), RequestedEnd = new DateTime(2026, 11, 4, 12, 0, 0) }],
            includeRestartSetup: false);
        var preview = await service.PreviewMultiSlotAsync(req);
        Assert.True(preview.Succeeded && preview.Data!.CanCommit);
        var commit = await service.CommitMultiSlotAsync(req with { PreviewToken = preview.Data.PreviewToken });
        Assert.True(commit.Succeeded, commit.Message);

        await using var afterDb = fixture.Factory.CreateDbContext();
        var orderAfter = await afterDb.ProductionWorkOrders.AsNoTracking().SingleAsync(x => x.Uid == w02.WorkOrderId);
        var machineAfter = await afterDb.ProductionWorkOrderMachines.AsNoTracking().SingleAsync(x => x.Uid == w02.MachineId);
        var materialAfter = await afterDb.ProductionWorkOrderMaterials.AsNoTracking().SingleAsync(x => x.WorkOrderOperationId == w02.OperationId);
        var costLayerAfter = await afterDb.StockFifoLayers.AsNoTracking().ToListAsync();

        Assert.Equal(orderBefore.SnapshotRevision, orderAfter.SnapshotRevision);
        Assert.Equal(orderBefore.SnapshotHash, orderAfter.SnapshotHash);
        Assert.Equal(orderBefore.PlannedQty, orderAfter.PlannedQty);
        Assert.Equal(orderBefore.RemainingQty, orderAfter.RemainingQty);
        Assert.Equal(orderBefore.GoodQty, orderAfter.GoodQty);
        Assert.Equal(machineBefore.PlannedCostAmount, machineAfter.PlannedCostAmount);
        Assert.Equal(machineBefore.CostPerOutputUnit, machineAfter.CostPerOutputUnit);
        Assert.Equal(materialBefore.RequiredQty, materialAfter.RequiredQty);
        Assert.Equal(materialBefore.RequiredBaseQty, materialAfter.RequiredBaseQty);
        Assert.Equal(costLayerBefore.Count, costLayerAfter.Count);
        Assert.Equal(costLayerBefore[0].RemainingQty, costLayerAfter[0].RemainingQty);
        Assert.Equal(costLayerBefore[0].CurrentUnitCost, costLayerAfter[0].CurrentUnitCost);
    }

    // -------------------------------------------------------------------------
    // Test 18: Real SQL Server migration, constraints, filtered unique index & rollback guard (Tests 25, 31, 45)
    // -------------------------------------------------------------------------
    [Fact]
    public async Task SqlServer_pin_migration_constraints_filtered_unique_index_and_rollback_guard()
    {
        var cs = ResolveScratchConnectionString();
        if (string.IsNullOrWhiteSpace(cs))
        {
            if (RequireSqlServer)
                Assert.Fail("ConnectionStrings:SqlServerTestConnection is required when ERPWEB_REQUIRE_SQLSERVER_TESTS=1.");
            return;
        }

        // Use a dedicated isolated schema-only scratch DB (same server, unique test DB name)
        // so rollback/drop column tests never collide with concurrent tests on the shared test DB.
        var baseBuilder = new SqlConnectionStringBuilder(cs);
        var isolatedDbName = $"{baseBuilder.InitialCatalog}_PinMig_{Guid.NewGuid():N}"[..48];
        var masterCs = new SqlConnectionStringBuilder(cs) { InitialCatalog = "master" }.ConnectionString;
        var isolatedCs = new SqlConnectionStringBuilder(cs) { InitialCatalog = isolatedDbName }.ConnectionString;

        await using (var masterConn = new SqlConnection(masterCs))
        {
            await masterConn.OpenAsync();
            await using var createCmd = masterConn.CreateCommand();
            createCmd.CommandText = $"CREATE DATABASE [{isolatedDbName}];";
            await createCmd.ExecuteNonQueryAsync();
        }

        try
        {
            var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(isolatedCs).Options;
            await using var db = new AppDbContext(options);
            await db.Database.EnsureCreatedAsync();

            var repoRoot = ResolveRepositoryRoot();
            var alterSql = await File.ReadAllTextAsync(Path.Combine(repoRoot, "scripts", "alter-prmachine-schedule-pinned-windows.sql"));
            var verifySql = await File.ReadAllTextAsync(Path.Combine(repoRoot, "scripts", "verify-prmachine-schedule-pinned-windows.sql"));
            var rollbackSql = await File.ReadAllTextAsync(Path.Combine(repoRoot, "scripts", "rollback-prmachine-schedule-pinned-windows.sql"));

            await using var conn = new SqlConnection(isolatedCs);
            await conn.OpenAsync();

            // 1. Clean DB with zero USER_WINDOW rows: rollback drops pin schema cleanly.
            await ExecuteSqlBatchesAsync(conn, rollbackSql);
            Assert.False(await MachineSchedulePlannerReadinessService.IsPinSchemaReadyAsync(db, CancellationToken.None));

            // 2. Apply additive migration TWICE (idempotent) + verify script -> PinSchemaReady = true.
            await ExecuteSqlBatchesAsync(conn, alterSql);
            await ExecuteSqlBatchesAsync(conn, alterSql);
            await ExecuteSqlBatchesAsync(conn, verifySql);
            Assert.True(await MachineSchedulePlannerReadinessService.IsPinSchemaReadyAsync(db, CancellationToken.None));

            // 3. Verify CK_PrMachineScheduleSegment_PinConsistency rejects invalid USER_WINDOW rows
            //    (null PinSlotKey, null SegmentSetID, planned completion outside requested window),
            //    and UX_PrMachineScheduleSegment_Set_PinSlotKey rejects duplicate (SegmentSetID, PinSlotKey)
            //    within one set while allowing the same PinSlotKey across historical superseded vs current sets.
            //    Use a fresh connection so SET XACT_ABORT ON from alterSql never auto-aborts test transactions.
            var validKey = Guid.NewGuid();
            await using (var checkConn = new SqlConnection(isolatedCs))
            {
                await checkConn.OpenAsync();
                await using var tx = (SqlTransaction)await checkConn.BeginTransactionAsync();

                // 3a. USER_WINDOW with NULL PinSlotKey -> rejected
                await Assert.ThrowsAsync<SqlException>(() => ExecuteNonQueryAsync(checkConn, tx, """
                    INSERT INTO dbo.PrMachineScheduleSegment
                        (CompanyCode, BranchCode, WorkOrderID, WorkOrderOperationID, WorkOrderMachineID, MachineCode,
                         SegmentSetID, SegmentSequence, SegmentKind, SegmentStatus, PlannedOutputQty, OutputUOM,
                         PlannedCycleCount, PlannedCycleSlots, ScheduledRunMinutes, ScheduledSetupSeconds, ScheduledConversionSeconds, ScheduledQueueSeconds,
                         PlannedStartDateTime, PlannedCompletionDateTime, MachineScheduleRevision, CreatedDate, CreatedBy,
                         PinPolicy, PinSlotKey, RequestedWindowStartDateTime, RequestedWindowEndDateTime)
                    VALUES
                        ('DEMO', 'HQ', 1, 1, 1, 'MC1', 100, 1, 'MANUAL_SPLIT', 'PLANNED', 1, 'EA',
                         1, 1, 10, 0, 0, 0,
                         '2026-11-04T08:00:00', '2026-11-04T12:00:00', 1, SYSUTCDATETIME(), 'TEST',
                         'USER_WINDOW', NULL, '2026-11-04T08:00:00', '2026-11-04T12:00:00');
                    """));

                // 3b. USER_WINDOW with NULL SegmentSetID -> rejected (proves set-first persist order requirement!)
                await Assert.ThrowsAsync<SqlException>(() => ExecuteNonQueryAsync(checkConn, tx, $"""
                    INSERT INTO dbo.PrMachineScheduleSegment
                        (CompanyCode, BranchCode, WorkOrderID, WorkOrderOperationID, WorkOrderMachineID, MachineCode,
                         SegmentSetID, SegmentSequence, SegmentKind, SegmentStatus, PlannedOutputQty, OutputUOM,
                         PlannedCycleCount, PlannedCycleSlots, ScheduledRunMinutes, ScheduledSetupSeconds, ScheduledConversionSeconds, ScheduledQueueSeconds,
                         PlannedStartDateTime, PlannedCompletionDateTime, MachineScheduleRevision, CreatedDate, CreatedBy,
                         PinPolicy, PinSlotKey, RequestedWindowStartDateTime, RequestedWindowEndDateTime)
                    VALUES
                        ('DEMO', 'HQ', 1, 1, 1, 'MC1', NULL, 1, 'MANUAL_SPLIT', 'PLANNED', 1, 'EA',
                         1, 1, 10, 0, 0, 0,
                         '2026-11-04T08:00:00', '2026-11-04T12:00:00', 1, SYSUTCDATETIME(), 'TEST',
                         'USER_WINDOW', '{validKey}', '2026-11-04T08:00:00', '2026-11-04T12:00:00');
                    """));

                // 3c. USER_WINDOW extending past RequestedWindowEndDateTime -> rejected
                await Assert.ThrowsAsync<SqlException>(() => ExecuteNonQueryAsync(checkConn, tx, $"""
                    INSERT INTO dbo.PrMachineScheduleSegment
                        (CompanyCode, BranchCode, WorkOrderID, WorkOrderOperationID, WorkOrderMachineID, MachineCode,
                         SegmentSetID, SegmentSequence, SegmentKind, SegmentStatus, PlannedOutputQty, OutputUOM,
                         PlannedCycleCount, PlannedCycleSlots, ScheduledRunMinutes, ScheduledSetupSeconds, ScheduledConversionSeconds, ScheduledQueueSeconds,
                         PlannedStartDateTime, PlannedCompletionDateTime, MachineScheduleRevision, CreatedDate, CreatedBy,
                         PinPolicy, PinSlotKey, RequestedWindowStartDateTime, RequestedWindowEndDateTime)
                    VALUES
                        ('DEMO', 'HQ', 1, 1, 1, 'MC1', 100, 1, 'MANUAL_SPLIT', 'PLANNED', 1, 'EA',
                         1, 1, 10, 0, 0, 0,
                         '2026-11-04T08:00:00', '2026-11-04T13:00:00', 1, SYSUTCDATETIME(), 'TEST',
                         'USER_WINDOW', '{validKey}', '2026-11-04T08:00:00', '2026-11-04T12:00:00');
                    """));

                // 3d. UX_PrMachineScheduleSegment_Set_PinSlotKey: duplicate (SegmentSetID, PinSlotKey) rejected;
                //     same PinSlotKey in a DIFFERENT historical SegmentSetID succeeds!
                await ExecuteNonQueryAsync(checkConn, tx, $"""
                    INSERT INTO dbo.PrMachineScheduleSegment
                        (CompanyCode, BranchCode, WorkOrderID, WorkOrderOperationID, WorkOrderMachineID, MachineCode,
                         SegmentSetID, SegmentSequence, SegmentKind, SegmentStatus, PlannedOutputQty, OutputUOM,
                         PlannedCycleCount, PlannedCycleSlots, ScheduledRunMinutes, ScheduledSetupSeconds, ScheduledConversionSeconds, ScheduledQueueSeconds,
                         PlannedStartDateTime, PlannedCompletionDateTime, MachineScheduleRevision, CreatedDate, CreatedBy,
                         PinPolicy, PinSlotKey, RequestedWindowStartDateTime, RequestedWindowEndDateTime)
                    VALUES
                        ('DEMO', 'HQ', 1, 1, 1, 'MC1', 100, 1, 'MANUAL_SPLIT', 'SUPERSEDED', 1, 'EA',
                         1, 1, 10, 0, 0, 0,
                         '2026-11-04T08:00:00', '2026-11-04T12:00:00', 1, SYSUTCDATETIME(), 'TEST',
                         'USER_WINDOW', '{validKey}', '2026-11-04T08:00:00', '2026-11-04T12:00:00');
                    """);
                await Assert.ThrowsAsync<SqlException>(() => ExecuteNonQueryAsync(checkConn, tx, $"""
                    INSERT INTO dbo.PrMachineScheduleSegment
                        (CompanyCode, BranchCode, WorkOrderID, WorkOrderOperationID, WorkOrderMachineID, MachineCode,
                         SegmentSetID, SegmentSequence, SegmentKind, SegmentStatus, PlannedOutputQty, OutputUOM,
                         PlannedCycleCount, PlannedCycleSlots, ScheduledRunMinutes, ScheduledSetupSeconds, ScheduledConversionSeconds, ScheduledQueueSeconds,
                         PlannedStartDateTime, PlannedCompletionDateTime, MachineScheduleRevision, CreatedDate, CreatedBy,
                         PinPolicy, PinSlotKey, RequestedWindowStartDateTime, RequestedWindowEndDateTime)
                    VALUES
                        ('DEMO', 'HQ', 1, 1, 1, 'MC1', 100, 2, 'MANUAL_SPLIT', 'PLANNED', 1, 'EA',
                         1, 1, 10, 0, 0, 0,
                         '2026-11-04T08:00:00', '2026-11-04T12:00:00', 1, SYSUTCDATETIME(), 'TEST',
                         'USER_WINDOW', '{validKey}', '2026-11-04T08:00:00', '2026-11-04T12:00:00');
                    """));
                await ExecuteNonQueryAsync(checkConn, tx, $"""
                    INSERT INTO dbo.PrMachineScheduleSegment
                        (CompanyCode, BranchCode, WorkOrderID, WorkOrderOperationID, WorkOrderMachineID, MachineCode,
                         SegmentSetID, SegmentSequence, SegmentKind, SegmentStatus, PlannedOutputQty, OutputUOM,
                         PlannedCycleCount, PlannedCycleSlots, ScheduledRunMinutes, ScheduledSetupSeconds, ScheduledConversionSeconds, ScheduledQueueSeconds,
                         PlannedStartDateTime, PlannedCompletionDateTime, MachineScheduleRevision, CreatedDate, CreatedBy,
                         PinPolicy, PinSlotKey, RequestedWindowStartDateTime, RequestedWindowEndDateTime)
                    VALUES
                        ('DEMO', 'HQ', 1, 1, 1, 'MC1', 101, 1, 'MANUAL_SPLIT', 'PLANNED', 1, 'EA',
                         1, 1, 10, 0, 0, 0,
                         '2026-11-04T08:00:00', '2026-11-04T12:00:00', 2, SYSUTCDATETIME(), 'TEST',
                         'USER_WINDOW', '{validKey}', '2026-11-04T08:00:00', '2026-11-04T12:00:00');
                    """);
                await tx.RollbackAsync();
            }

            // 4. Test 45: Rollback MUST REFUSE (THROW 51020) when even a historical SUPERSEDED USER_WINDOW row exists!
            await ExecuteNonQueryAsync(conn, null, $"""
                INSERT INTO dbo.PrMachineScheduleSegment
                    (CompanyCode, BranchCode, WorkOrderID, WorkOrderOperationID, WorkOrderMachineID, MachineCode,
                     SegmentSetID, SegmentSequence, SegmentKind, SegmentStatus, PlannedOutputQty, OutputUOM,
                     PlannedCycleCount, PlannedCycleSlots, ScheduledRunMinutes, ScheduledSetupSeconds, ScheduledConversionSeconds, ScheduledQueueSeconds,
                     PlannedStartDateTime, PlannedCompletionDateTime, MachineScheduleRevision, CreatedDate, CreatedBy,
                     PinPolicy, PinSlotKey, RequestedWindowStartDateTime, RequestedWindowEndDateTime)
                VALUES
                    ('DEMO', 'HQ', 1, 1, 1, 'MC1', 100, 1, 'MANUAL_SPLIT', 'SUPERSEDED', 1, 'EA',
                     1, 1, 10, 0, 0, 0,
                     '2026-11-04T08:00:00', '2026-11-04T12:00:00', 1, SYSUTCDATETIME(), 'TEST',
                     'USER_WINDOW', '{validKey}', '2026-11-04T08:00:00', '2026-11-04T12:00:00');
                """);
            var ex = await Assert.ThrowsAsync<SqlException>(() => ExecuteSqlBatchesAsync(conn, rollbackSql));
            Assert.Equal(51020, ex.Number);
            Assert.True(await MachineSchedulePlannerReadinessService.IsPinSchemaReadyAsync(db, CancellationToken.None));
        }
        finally
        {
            SqlConnection.ClearAllPools();
            await using var masterConn = new SqlConnection(masterCs);
            await masterConn.OpenAsync();
            await using var dropCmd = masterConn.CreateCommand();
            dropCmd.CommandText = $"""
                IF DB_ID(N'{isolatedDbName}') IS NOT NULL
                BEGIN
                    ALTER DATABASE [{isolatedDbName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                    DROP DATABASE [{isolatedDbName}];
                END;
                """;
            await dropCmd.ExecuteNonQueryAsync();
        }
    }

    // -------------------------------------------------------------------------
    // Test 19: Real SQL Server concurrent multi-slot commits (Tests 17, 31)
    // -------------------------------------------------------------------------
    [Fact]
    public async Task SqlServer_concurrent_multi_slot_commits_prevent_overlap_and_enforce_set_first_constraints()
    {
        var cs = ResolveScratchConnectionString();
        if (string.IsNullOrWhiteSpace(cs))
        {
            if (RequireSqlServer)
                Assert.Fail("ConnectionStrings:SqlServerTestConnection is required when ERPWEB_REQUIRE_SQLSERVER_TESTS=1.");
            return;
        }

        await using var fixture = await MultiSlotFixture.CreateSqlServerAsync(cs);
        var w01 = await fixture.SeedWorkOrderAsync(
            $"W01-{fixture.MachineCode}", plannedQty: 96m, cycleSeconds: 600m,
            start: new DateTime(2026, 11, 2, 8, 0, 0),
            completion: new DateTime(2026, 11, 3, 17, 0, 0));
        var w02 = await fixture.SeedWorkOrderAsync(
            $"W02-{fixture.MachineCode}", plannedQty: 96m, cycleSeconds: 600m,
            start: new DateTime(2026, 11, 4, 8, 0, 0),
            completion: new DateTime(2026, 11, 5, 17, 0, 0));
        await fixture.BackfillSegmentsAsync();

        var service1 = fixture.CreateAdvancedService();
        var service2 = fixture.CreateAdvancedService();

        // Both planners concurrently preview pinning their WO on 04 Nov 08:00-17:00
        var reqW01 = await fixture.BuildRequestAsync(w01.WorkOrderId, w01.OperationId, w01.MachineId,
            slots: [new MachineScheduleMultiSlotInput
            {
                PinSlotKey = Guid.NewGuid(),
                RequestedStart = new DateTime(2026, 11, 4, 8, 0, 0),
                RequestedEnd = new DateTime(2026, 11, 4, 17, 0, 0),
                Mode = MachineScheduleMultiSlotMode.FillWindow
            }],
            includeRestartSetup: false);
        var reqW02 = await fixture.BuildRequestAsync(w02.WorkOrderId, w02.OperationId, w02.MachineId,
            slots: [new MachineScheduleMultiSlotInput
            {
                PinSlotKey = Guid.NewGuid(),
                RequestedStart = new DateTime(2026, 11, 4, 8, 0, 0),
                RequestedEnd = new DateTime(2026, 11, 4, 17, 0, 0),
                Mode = MachineScheduleMultiSlotMode.FillWindow
            }],
            includeRestartSetup: false);

        var p1 = await service1.PreviewMultiSlotAsync(reqW01);
        var p2 = await service2.PreviewMultiSlotAsync(reqW02);
        Assert.True(p1.Succeeded && p1.Data!.CanCommit, string.Join(" | ", p1.Data?.Blockers ?? [p1.Message ?? ""]));
        Assert.True(p2.Succeeded && p2.Data!.CanCommit, string.Join(" | ", p2.Data?.Blockers ?? [p2.Message ?? ""]));

        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = 0;
        async Task<IvMasterOperationResult<MachineScheduleMultiSlotCommitResult>> RunAsync(
            MachineScheduleAdvancedPlanningService svc, MachineScheduleMultiSlotRequest req, string token)
        {
            if (Interlocked.Increment(ref ready) == 2)
                barrier.TrySetResult();
            await barrier.Task;
            return await svc.CommitMultiSlotAsync(req with { PreviewToken = token });
        }

        var results = await Task.WhenAll(
            RunAsync(service1, reqW01, p1.Data.PreviewToken!),
            RunAsync(service2, reqW02, p2.Data.PreviewToken!));

        Assert.Single(results, r => r.Succeeded);
        Assert.Single(results, r => !r.Succeeded);

        // Verify zero overlapping allocations on SQL Server, valid non-null SegmentSetID, and 1-to-1 links
        await using var verify = fixture.Factory.CreateDbContext();
        var allocs = await verify.ProductionMachineScheduleAllocations.AsNoTracking()
            .Where(a => a.MachineCode == fixture.MachineCode)
            .OrderBy(a => a.StartDateTime)
            .ToListAsync();
        Assert.NotEmpty(allocs);
        for (var i = 1; i < allocs.Count; i++)
        {
            Assert.True(allocs[i - 1].EndDateTime <= allocs[i].StartDateTime,
                $"SQL Server overlap: {allocs[i - 1].StartDateTime}-{allocs[i - 1].EndDateTime} vs {allocs[i].StartDateTime}-{allocs[i].EndDateTime}");
        }

        var allocIds = allocs.Select(a => a.Uid).ToList();
        var links = await verify.ProductionMachineScheduleAllocationSegments.AsNoTracking()
            .Where(l => allocIds.Contains(l.AllocationId))
            .ToListAsync();
        Assert.Equal(allocs.Count, links.Count);

        var currentPinned = await verify.ProductionMachineScheduleSegments.AsNoTracking()
            .Where(s => s.MachineCode == fixture.MachineCode
                && s.SegmentStatus != ProductionMachineScheduleSegmentStatuses.Superseded
                && s.PinPolicy == ProductionMachineSchedulePinPolicies.UserWindow)
            .ToListAsync();
        var singlePin = Assert.Single(currentPinned);
        Assert.NotNull(singlePin.SegmentSetId);
        Assert.NotNull(singlePin.PinSlotKey);
    }

    // -------------------------------------------------------------------------
    // Test 20: Real SQL Server fault-injection atomic rollback across all persist stages (Tests 20, 31)
    // -------------------------------------------------------------------------
    [Theory]
    [InlineData("AfterSupersede")]
    [InlineData("AfterSets")]
    [InlineData("AfterSegments")]
    [InlineData("AfterAllocations")]
    public async Task SqlServer_fault_injection_mid_commit_rolls_back_atomically_under_real_constraints(string failStage)
    {
        var cs = ResolveScratchConnectionString();
        if (string.IsNullOrWhiteSpace(cs))
        {
            if (RequireSqlServer)
                Assert.Fail("ConnectionStrings:SqlServerTestConnection is required when ERPWEB_REQUIRE_SQLSERVER_TESTS=1.");
            return;
        }

        await using var fixture = await MultiSlotFixture.CreateSqlServerAsync(cs);
        var w01 = await fixture.SeedWorkOrderAsync(
            $"W01F-{fixture.MachineCode}", 48m, 600m,
            new DateTime(2026, 11, 2, 8, 0, 0), new DateTime(2026, 11, 2, 17, 0, 0));
        var w02 = await fixture.SeedWorkOrderAsync(
            $"W02F-{fixture.MachineCode}", 48m, 600m,
            new DateTime(2026, 11, 3, 8, 0, 0), new DateTime(2026, 11, 3, 17, 0, 0));
        await fixture.BackfillSegmentsAsync();

        var service = fixture.CreateAdvancedService();
        var req = await fixture.BuildRequestAsync(w02.WorkOrderId, w02.OperationId, w02.MachineId,
            slots: [new MachineScheduleMultiSlotInput
            {
                PinSlotKey = Guid.NewGuid(),
                RequestedStart = new DateTime(2026, 11, 2, 8, 0, 0),
                RequestedEnd = new DateTime(2026, 11, 2, 17, 0, 0)
            }],
            includeRestartSetup: false);
        var preview = await service.PreviewMultiSlotAsync(req);
        Assert.True(preview.Succeeded && preview.Data!.CanCommit, string.Join(" | ", preview.Data?.Blockers ?? [preview.Message ?? ""]));

        var beforeState = await fixture.CaptureScheduleStateForMachineAsync(fixture.MachineCode);

        service.OnPersistStageAsync = stage =>
            string.Equals(stage, failStage, StringComparison.Ordinal)
                ? throw new InvalidOperationException($"SQL Server injected fault at {stage}")
                : Task.CompletedTask;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CommitMultiSlotAsync(req with { PreviewToken = preview.Data.PreviewToken }));

        var afterState = await fixture.CaptureScheduleStateForMachineAsync(fixture.MachineCode);
        Assert.Equal(beforeState, afterState);
    }

    private static async Task ExecuteNonQueryAsync(SqlConnection conn, SqlTransaction? tx, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task ExecuteSqlBatchesAsync(SqlConnection conn, string script)
    {
        var batches = Regex.Split(script, @"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase);
        foreach (var batch in batches)
        {
            if (string.IsNullOrWhiteSpace(batch))
                continue;
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = batch;
            await cmd.ExecuteNonQueryAsync();
        }
    }

    private static string ResolveRepositoryRoot()
    {
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory }.Distinct())
        {
            for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "ErpWeb.slnx")))
                    return dir.FullName;
            }
        }
        throw new DirectoryNotFoundException("Unable to locate repository root.");
    }

    private sealed record SeededWo(
        long WorkOrderId,
        long OperationId,
        long MachineId,
        byte[] OrderRowVersion,
        byte[] MachineRowVersion);

    private sealed record SeededTwoStage(
        long WorkOrderId,
        long Op10Id,
        long Op10MachineId,
        long Op20Id,
        long Op20MachineId);

    private sealed class MultiSlotFixture : IAsyncDisposable
    {
        private static readonly DateOnly HorizonStart = new(2026, 11, 1);
        private static readonly DateOnly HorizonEnd = new(2026, 12, 10);
        private readonly SqliteConnection? _connection;
        private readonly FakeProductionCalendarScheduleDataLoader _calendars = new();

        private MultiSlotFixture(SqliteConnection? connection, TestDbContextFactory factory, string machineCode, string branchCode)
        {
            _connection = connection;
            Factory = factory;
            MachineCode = machineCode;
            BranchCode = branchCode;
        }

        public TestDbContextFactory Factory { get; }
        public string MachineCode { get; }
        public string BranchCode { get; }
        private bool IsSqlite => _connection is not null;

        public static async Task<MultiSlotFixture> CreateAsync()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
            var factory = new TestDbContextFactory(options);
            await using (var db = factory.CreateDbContext())
                await db.Database.EnsureCreatedAsync();
            return new MultiSlotFixture(connection, factory, "MC1", "HQ");
        }

        public static async Task<MultiSlotFixture> CreateSqlServerAsync(string connectionString)
        {
            var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(connectionString).Options;
            var factory = new TestDbContextFactory(options);
            await using (var db = factory.CreateDbContext())
                await db.Database.EnsureCreatedAsync();
            var suffix = Guid.NewGuid().ToString("N").ToUpperInvariant();
            var uniqueMachine = "M" + suffix[..9];
            var uniqueBranch = "B" + suffix[..4];
            return new MultiSlotFixture(null, factory, uniqueMachine, uniqueBranch);
        }

        public async Task SeedUomConversionAsync(string itemCode, string fromUom, string toUom, decimal factor)
        {
            await using var db = Factory.CreateDbContext();
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF;");
            db.IvItemUomConversions.Add(new IvItemUomConversion
            {
                CompanyCode = "DEMO",
                ItemCode = itemCode,
                FromUom = fromUom,
                ToUom = toUom,
                FromQty = 1m,
                ToQty = factor,
                IsActive = true
            });
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = ON;");
        }

        public async Task<SeededWo> SeedWorkOrderAsync(
            string workOrderNo,
            decimal plannedQty,
            decimal cycleSeconds,
            DateTime start,
            DateTime completion,
            string productCode = "FG-1",
            string outputUom = "EA",
            decimal outputPerCycle = 1m,
            string? outputPerCycleUom = null,
            decimal setupMinutes = 0m,
            string schedulingDirection = ProductionSchedulingDirections.Forward,
            bool isLegacySnapshot = false,
            decimal processedQty = 0m,
            DateTime? drRequiredDate = null,
            bool skipAllocation = false)
        {
            var data = await _calendars.LoadAsync("DEMO", MachineCode, HorizonStart, HorizonEnd);
            var sourceHash = WorkOrderScheduleSourceHasher.Compute(data, HorizonStart, HorizonEnd);

            await using var db = Factory.CreateDbContext();
            if (IsSqlite)
                await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF;");

            var bom = await db.PrBomHdrs.FirstOrDefaultAsync(x => x.CompanyCode == "DEMO" && x.ProdCode == productCode);
            if (bom is null)
            {
                bom = new PrBomHdr
                {
                    CompanyCode = "DEMO",
                    ProdCode = productCode,
                    DefinitionCode = PrProductDefinitionCodes.Standard,
                    Version = 1,
                    Status = PrBomStatuses.Active,
                    EffectiveFrom = new DateTime(2026, 1, 1),
                    BaseQty = 1m,
                    BaseUom = outputUom,
                    BranchCode = BranchCode,
                    LocationCode = "SITE"
                };
                db.PrBomHdrs.Add(bom);
                await db.SaveChangesAsync();
            }

            long? drId = null;
            if (drRequiredDate.HasValue)
            {
                var dr = new SaDeliveryRequest
                {
                    CompanyCode = "DEMO",
                    BranchCode = BranchCode,
                    DeliveryRequestNo = $"DR-{workOrderNo}",
                    ProductCode = productCode,
                    ProductionUom = outputUom,
                    RequestedQty = plannedQty,
                    RequiredDate = drRequiredDate.Value,
                    Status = SaDeliveryRequestStatuses.Released,
                    Priority = SaDeliveryRequestPriorities.Normal,
                    CreatedBy = "test",
                    CreatedDate = new DateTime(2026, 10, 15)
                };
                db.SaDeliveryRequests.Add(dr);
                await db.SaveChangesAsync();
                drId = dr.Uid;
            }

            var remainingQty = Math.Max(0m, plannedQty - processedQty);
            var order = new ProductionWorkOrder
            {
                CompanyCode = "DEMO",
                BranchCode = BranchCode,
                LocationCode = "SITE",
                WorkOrderNo = workOrderNo,
                SnapshotRevision = 1,
                SnapshotHash = new string('A', 64),
                SnapshotHashVersion = ProductionSnapshotHashVersions.Current,
                SnapshotFormatVersion = ProductionSnapshotFormatVersions.Current,
                IsLegacySnapshot = isLegacySnapshot,
                SourceDefinitionCode = PrProductDefinitionCodes.Standard,
                DefinitionEffectiveDate = new DateTime(2026, 9, 1),
                ProductCode = productCode,
                OutputUom = outputUom,
                SourceBomHdrId = bom.Uid,
                SourceBomVersion = 1,
                BomBaseQty = 1m,
                BomBaseUom = outputUom,
                PlannedQty = plannedQty,
                GoodQty = processedQty,
                RemainingQty = remainingQty,
                PlannedStartDateTime = start,
                PlannedCompletionDateTime = completion,
                SchedulingDirection = schedulingDirection,
                ScheduleRevision = 0,
                Status = processedQty > 0m ? ProductionWorkOrderStatuses.InProgress : ProductionWorkOrderStatuses.Released,
                SourceType = drId.HasValue ? ProductionSourceTypes.DeliveryRequest : ProductionSourceTypes.Manual,
                RowVersion = [1]
            };

            var step = new ProductionWorkOrderRouteStep
            {
                WorkOrder = order,
                StageSequence = 10,
                WorkCentreCode = "WC1",
                OutputItemCode = productCode,
                OutputType = PrRouteOutputTypes.FinishedGoods,
                OutputBaseQty = 1m,
                OutputUom = outputUom,
                OutputBaseUom = outputUom,
                OutputConversionFactorToBase = 1m,
                PlannedQty = plannedQty,
                PlannedStartDateTime = start,
                PlannedCompletionDateTime = completion,
                RowVersion = [2]
            };

            var op = new ProductionWorkOrderOperation
            {
                WorkOrder = order,
                RouteStep = step,
                SequenceNo = 10,
                ProcessSequence = 10,
                ProcessType = PrProcessTypes.Machine,
                OperationCode = "OP10",
                IsFinalOperation = true,
                PlannedQty = plannedQty,
                PlannedOutputQty = plannedQty,
                ProcessedQty = processedQty,
                RemainingQty = remainingQty,
                PlannedOutputUom = outputUom,
                PlannedStartDateTime = start,
                PlannedCompletionDateTime = completion,
                ScheduleSourceHash = sourceHash,
                CalendarSourceType = ProductionCalendarSourceTypes.Machine,
                CalendarHorizonStart = HorizonStart.ToDateTime(TimeOnly.MinValue),
                CalendarHorizonEnd = HorizonEnd.ToDateTime(TimeOnly.MinValue),
                RowVersion = [3]
            };

            var cycles = Math.Ceiling(plannedQty / outputPerCycle);
            var runMinutes = Math.Round((cycles * cycleSeconds) / 60m, 4, MidpointRounding.AwayFromZero);
            var machine = new ProductionWorkOrderMachine
            {
                Operation = op,
                MachineCode = MachineCode,
                IsDefault = true,
                IsSelected = true,
                Priority = 1,
                ParallelMachineCount = 1,
                CycleQuantityMode = ProductionMachineCycleQuantityModes.Discrete,
                OutputPerCycle = outputPerCycle,
                OutputPerCycleUom = outputPerCycleUom ?? outputUom,
                PlannedCycleCount = cycles,
                PlannedCycleSlots = cycles,
                CycleSeconds = cycleSeconds,
                SetupSeconds = setupMinutes * 60m,
                PlannedRunMinutes = runMinutes,
                PlannedCostAmount = 120.50m,
                CostPerOutputUnit = 2.50m,
                PlannedStartDateTime = start,
                PlannedCompletionDateTime = completion,
                ScheduleRevision = 0,
                ScheduleSourceHash = sourceHash,
                CalendarHorizonStart = HorizonStart.ToDateTime(TimeOnly.MinValue),
                CalendarHorizonEnd = HorizonEnd.ToDateTime(TimeOnly.MinValue),
                RowVersion = [4]
            };

            op.Machines.Add(machine);
            step.Operations.Add(op);
            order.RouteSteps.Add(step);
            order.Operations.Add(op);

            db.ProductionWorkOrders.Add(order);
            await db.SaveChangesAsync();

            if (drId.HasValue)
            {
                db.PrWorkOrderDemandAllocations.Add(new PrWorkOrderDemandAllocation
                {
                    CompanyCode = "DEMO",
                    BranchCode = BranchCode,
                    WorkOrderId = order.Uid,
                    DeliveryRequestId = drId.Value,
                    AllocatedQty = plannedQty,
                    IsActive = true,
                    CreatedBy = "test",
                    CreatedDate = new DateTime(2026, 10, 15)
                });
                await db.SaveChangesAsync();
            }

            if (!skipAllocation)
            {
                // Split allocation fragments across Mon-Fri 08:00-12:00 / 13:00-17:00
                var fragments = SplitShiftFragments(start, completion);
                var fragNo = 1;
                foreach (var frag in fragments)
                {
                    db.ProductionMachineScheduleAllocations.Add(new ProductionMachineScheduleAllocation
                    {
                        CompanyCode = order.CompanyCode,
                        BranchCode = order.BranchCode,
                        MachineCode = machine.MachineCode,
                        WorkOrderId = order.Uid,
                        WorkOrderOperationId = op.Uid,
                        WorkOrderMachineId = machine.Uid,
                        ScheduleRevision = 0,
                        FragmentNo = fragNo++,
                        StartDateTime = frag.Start,
                        EndDateTime = frag.End,
                        ScheduleSourceHash = sourceHash,
                        CreatedDate = new DateTime(2026, 10, 31),
                        CreatedBy = "test"
                    });
                }
                await db.SaveChangesAsync();
            }

            if (IsSqlite)
                await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = ON;");
            return new SeededWo(order.Uid, op.Uid, machine.Uid, order.RowVersion, machine.RowVersion);
        }

        public async Task<SeededTwoStage> SeedTwoStageWorkOrderWithParallelAndDrAsync(
            string workOrderNo,
            DateTime drRequiredDate)
        {
            var data1 = await _calendars.LoadAsync("DEMO", "MC1", HorizonStart, HorizonEnd);
            var hash1 = WorkOrderScheduleSourceHasher.Compute(data1, HorizonStart, HorizonEnd);
            var data2 = await _calendars.LoadAsync("DEMO", "MC2", HorizonStart, HorizonEnd);
            var hash2 = WorkOrderScheduleSourceHasher.Compute(data2, HorizonStart, HorizonEnd);
            var data3 = await _calendars.LoadAsync("DEMO", "MC3", HorizonStart, HorizonEnd);
            var hash3 = WorkOrderScheduleSourceHasher.Compute(data3, HorizonStart, HorizonEnd);

            await using var db = Factory.CreateDbContext();
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF;");

            var bom = new PrBomHdr
            {
                CompanyCode = "DEMO", ProdCode = "FG-DEP", DefinitionCode = PrProductDefinitionCodes.Standard,
                Version = 1, Status = PrBomStatuses.Active, EffectiveFrom = new DateTime(2026, 1, 1),
                BaseQty = 1m, BaseUom = "EA", BranchCode = "HQ", LocationCode = "SITE"
            };
            db.PrBomHdrs.Add(bom);
            await db.SaveChangesAsync();

            var order = new ProductionWorkOrder
            {
                CompanyCode = "DEMO", BranchCode = "HQ", LocationCode = "SITE",
                WorkOrderNo = workOrderNo, SnapshotRevision = 1, SnapshotHash = new string('B', 64),
                SnapshotHashVersion = ProductionSnapshotHashVersions.Current,
                SnapshotFormatVersion = ProductionSnapshotFormatVersions.Current,
                IsLegacySnapshot = false,
                SourceDefinitionCode = PrProductDefinitionCodes.Standard,
                DefinitionEffectiveDate = new DateTime(2026, 9, 1),
                ProductCode = "FG-DEP", OutputUom = "EA", SourceBomHdrId = bom.Uid, SourceBomVersion = 1,
                BomBaseQty = 1m, BomBaseUom = "EA", PlannedQty = 24m, RemainingQty = 24m,
                PlannedStartDateTime = new DateTime(2026, 11, 2, 8, 0, 0),
                PlannedCompletionDateTime = new DateTime(2026, 11, 3, 12, 0, 0),
                SchedulingDirection = ProductionSchedulingDirections.Forward,
                Status = ProductionWorkOrderStatuses.Released,
                SourceType = ProductionSourceTypes.Manual,
                RowVersion = [1]
            };

            var step1 = new ProductionWorkOrderRouteStep
            {
                WorkOrder = order, StageSequence = 10, WorkCentreCode = "WC1",
                OutputItemCode = "WIP-1", OutputType = PrRouteOutputTypes.WipStocked,
                OutputBaseQty = 1m, OutputUom = "EA", OutputBaseUom = "EA", OutputConversionFactorToBase = 1m,
                PlannedQty = 24m,
                PlannedStartDateTime = new DateTime(2026, 11, 2, 8, 0, 0),
                PlannedCompletionDateTime = new DateTime(2026, 11, 2, 12, 0, 0),
                RowVersion = [2]
            };
            var step2 = new ProductionWorkOrderRouteStep
            {
                WorkOrder = order, StageSequence = 20, WorkCentreCode = "WC2",
                OutputItemCode = "FG-DEP", OutputType = PrRouteOutputTypes.FinishedGoods,
                OutputBaseQty = 1m, OutputUom = "EA", OutputBaseUom = "EA", OutputConversionFactorToBase = 1m,
                PlannedQty = 24m,
                PlannedStartDateTime = new DateTime(2026, 11, 3, 8, 0, 0),
                PlannedCompletionDateTime = new DateTime(2026, 11, 3, 12, 0, 0),
                RowVersion = [3]
            };

            var op10 = new ProductionWorkOrderOperation
            {
                WorkOrder = order, RouteStep = step1, SequenceNo = 10, ProcessSequence = 10,
                ProcessType = PrProcessTypes.Machine, OperationCode = "OP10", IsFinalOperation = false,
                PlannedQty = 24m, PlannedOutputQty = 24m, RemainingQty = 24m, PlannedOutputUom = "EA",
                PlannedStartDateTime = new DateTime(2026, 11, 2, 8, 0, 0),
                PlannedCompletionDateTime = new DateTime(2026, 11, 2, 12, 0, 0),
                ScheduleSourceHash = hash1, CalendarSourceType = ProductionCalendarSourceTypes.Machine,
                CalendarHorizonStart = HorizonStart.ToDateTime(TimeOnly.MinValue),
                CalendarHorizonEnd = HorizonEnd.ToDateTime(TimeOnly.MinValue),
                RowVersion = [4]
            };
            var op10Parallel = new ProductionWorkOrderOperation
            {
                WorkOrder = order, RouteStep = step1, SequenceNo = 15, ProcessSequence = 10, // SAME Stage & ProcessSeq!
                ProcessType = PrProcessTypes.Machine, OperationCode = "OP10B", IsFinalOperation = false,
                PlannedQty = 24m, PlannedOutputQty = 24m, RemainingQty = 24m, PlannedOutputUom = "EA",
                PlannedStartDateTime = new DateTime(2026, 11, 2, 8, 0, 0),
                PlannedCompletionDateTime = new DateTime(2026, 11, 2, 12, 0, 0),
                ScheduleSourceHash = hash3, CalendarSourceType = ProductionCalendarSourceTypes.Machine,
                CalendarHorizonStart = HorizonStart.ToDateTime(TimeOnly.MinValue),
                CalendarHorizonEnd = HorizonEnd.ToDateTime(TimeOnly.MinValue),
                RowVersion = [5]
            };
            var op20 = new ProductionWorkOrderOperation
            {
                WorkOrder = order, RouteStep = step2, SequenceNo = 20, ProcessSequence = 10,
                ProcessType = PrProcessTypes.Machine, OperationCode = "OP20", IsFinalOperation = true,
                PlannedQty = 24m, PlannedOutputQty = 24m, RemainingQty = 24m, PlannedOutputUom = "EA",
                PlannedStartDateTime = new DateTime(2026, 11, 3, 8, 0, 0),
                PlannedCompletionDateTime = new DateTime(2026, 11, 3, 12, 0, 0),
                ScheduleSourceHash = hash2, CalendarSourceType = ProductionCalendarSourceTypes.Machine,
                CalendarHorizonStart = HorizonStart.ToDateTime(TimeOnly.MinValue),
                CalendarHorizonEnd = HorizonEnd.ToDateTime(TimeOnly.MinValue),
                RowVersion = [6]
            };

            var m1 = new ProductionWorkOrderMachine
            {
                Operation = op10, MachineCode = "MC1", IsDefault = true, IsSelected = true, Priority = 1,
                ParallelMachineCount = 1, CycleQuantityMode = ProductionMachineCycleQuantityModes.Discrete,
                OutputPerCycle = 1m, OutputPerCycleUom = "EA", PlannedCycleCount = 24m, PlannedCycleSlots = 24m,
                CycleSeconds = 600m, PlannedRunMinutes = 240m,
                PlannedStartDateTime = op10.PlannedStartDateTime, PlannedCompletionDateTime = op10.PlannedCompletionDateTime,
                ScheduleSourceHash = hash1, CalendarHorizonStart = HorizonStart.ToDateTime(TimeOnly.MinValue),
                CalendarHorizonEnd = HorizonEnd.ToDateTime(TimeOnly.MinValue), RowVersion = [7]
            };
            var m3 = new ProductionWorkOrderMachine
            {
                Operation = op10Parallel, MachineCode = "MC3", IsDefault = true, IsSelected = true, Priority = 1,
                ParallelMachineCount = 1, CycleQuantityMode = ProductionMachineCycleQuantityModes.Discrete,
                OutputPerCycle = 1m, OutputPerCycleUom = "EA", PlannedCycleCount = 24m, PlannedCycleSlots = 24m,
                CycleSeconds = 600m, PlannedRunMinutes = 240m,
                PlannedStartDateTime = op10Parallel.PlannedStartDateTime, PlannedCompletionDateTime = op10Parallel.PlannedCompletionDateTime,
                ScheduleSourceHash = hash3, CalendarHorizonStart = HorizonStart.ToDateTime(TimeOnly.MinValue),
                CalendarHorizonEnd = HorizonEnd.ToDateTime(TimeOnly.MinValue), RowVersion = [8]
            };
            var m2 = new ProductionWorkOrderMachine
            {
                Operation = op20, MachineCode = "MC2", IsDefault = true, IsSelected = true, Priority = 1,
                ParallelMachineCount = 1, CycleQuantityMode = ProductionMachineCycleQuantityModes.Discrete,
                OutputPerCycle = 1m, OutputPerCycleUom = "EA", PlannedCycleCount = 24m, PlannedCycleSlots = 24m,
                CycleSeconds = 600m, PlannedRunMinutes = 240m,
                PlannedStartDateTime = op20.PlannedStartDateTime, PlannedCompletionDateTime = op20.PlannedCompletionDateTime,
                ScheduleSourceHash = hash2, CalendarHorizonStart = HorizonStart.ToDateTime(TimeOnly.MinValue),
                CalendarHorizonEnd = HorizonEnd.ToDateTime(TimeOnly.MinValue), RowVersion = [9]
            };

            op10.Machines.Add(m1);
            op10Parallel.Machines.Add(m3);
            op20.Machines.Add(m2);
            step1.Operations.Add(op10);
            step1.Operations.Add(op10Parallel);
            step2.Operations.Add(op20);
            order.RouteSteps.Add(step1);
            order.RouteSteps.Add(step2);
            order.Operations.Add(op10);
            order.Operations.Add(op10Parallel);
            order.Operations.Add(op20);

            db.ProductionWorkOrders.Add(order);
            await db.SaveChangesAsync();

            // Add INTERNAL_ROUTE_WIP material link from step1 -> op20
            db.ProductionWorkOrderMaterials.Add(new ProductionWorkOrderMaterial
            {
                WorkOrderId = order.Uid,
                WorkOrderOperationId = op20.Uid,
                LineNo = 1,
                ComponentCode = "WIP-1",
                SupplySource = PrMaterialSupplySources.InternalRouteWip,
                ProducingRouteStepId = step1.Uid,
                RequiredQty = 24m,
                RequiredUom = "EA",
                RequiredBaseQty = 24m,
                BaseUom = "EA",
                ConversionFactorToBase = 1m
            });

            foreach (var (op, m, h) in new[] { (op10, m1, hash1), (op10Parallel, m3, hash3), (op20, m2, hash2) })
            {
                db.ProductionMachineScheduleAllocations.Add(new ProductionMachineScheduleAllocation
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", MachineCode = m.MachineCode,
                    WorkOrderId = order.Uid, WorkOrderOperationId = op.Uid, WorkOrderMachineId = m.Uid,
                    ScheduleRevision = 0, FragmentNo = 1,
                    StartDateTime = m.PlannedStartDateTime!.Value, EndDateTime = m.PlannedCompletionDateTime!.Value,
                    ScheduleSourceHash = h, CreatedDate = new DateTime(2026, 10, 31), CreatedBy = "test"
                });
            }
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = ON;");

            return new SeededTwoStage(order.Uid, op10.Uid, m1.Uid, op20.Uid, m2.Uid);
        }

        public async Task SeedExternalBranchAllocationAsync(string branchCode, string secretWoNo, DateTime start, DateTime end)
        {
            var data = await _calendars.LoadAsync("DEMO", MachineCode, HorizonStart, HorizonEnd);
            var sourceHash = WorkOrderScheduleSourceHasher.Compute(data, HorizonStart, HorizonEnd);

            await using var db = Factory.CreateDbContext();
            if (IsSqlite)
                await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF;");
            var extOrder = new ProductionWorkOrder
            {
                CompanyCode = "DEMO", BranchCode = branchCode, LocationCode = "EXT",
                WorkOrderNo = secretWoNo, SnapshotRevision = 1, SnapshotHash = new string('E', 64),
                ProductCode = "SECRET-FG", OutputUom = "EA", SourceBomHdrId = 1, SourceBomVersion = 1,
                BomBaseQty = 1m, BomBaseUom = "EA", PlannedQty = 24m, RemainingQty = 24m,
                PlannedStartDateTime = start, PlannedCompletionDateTime = end,
                SchedulingDirection = ProductionSchedulingDirections.Forward,
                Status = ProductionWorkOrderStatuses.Released,
                SourceType = ProductionSourceTypes.Manual,
                RowVersion = [1]
            };
            var extStep = new ProductionWorkOrderRouteStep
            {
                WorkOrder = extOrder, StageSequence = 10, WorkCentreCode = "WC1",
                OutputItemCode = "SECRET-FG", OutputType = PrRouteOutputTypes.FinishedGoods,
                OutputBaseQty = 1m, OutputUom = "EA", OutputBaseUom = "EA", OutputConversionFactorToBase = 1m,
                PlannedQty = 24m, PlannedStartDateTime = start, PlannedCompletionDateTime = end, RowVersion = [2]
            };
            var extOp = new ProductionWorkOrderOperation
            {
                WorkOrder = extOrder, RouteStep = extStep, SequenceNo = 10, ProcessSequence = 10,
                ProcessType = PrProcessTypes.Machine, OperationCode = "OP10", IsFinalOperation = true,
                PlannedQty = 24m, PlannedOutputQty = 24m, RemainingQty = 24m, PlannedOutputUom = "EA",
                PlannedStartDateTime = start, PlannedCompletionDateTime = end,
                ScheduleSourceHash = sourceHash, CalendarSourceType = ProductionCalendarSourceTypes.Machine,
                CalendarHorizonStart = HorizonStart.ToDateTime(TimeOnly.MinValue),
                CalendarHorizonEnd = HorizonEnd.ToDateTime(TimeOnly.MinValue), RowVersion = [3]
            };
            var extMachine = new ProductionWorkOrderMachine
            {
                Operation = extOp, MachineCode = "MC1", IsDefault = true, IsSelected = true, Priority = 1,
                ParallelMachineCount = 1, OutputPerCycle = 1m, OutputPerCycleUom = "EA",
                PlannedCycleCount = 24m, PlannedCycleSlots = 24m, CycleSeconds = 600m, PlannedRunMinutes = 240m,
                PlannedStartDateTime = start, PlannedCompletionDateTime = end,
                ScheduleSourceHash = sourceHash, CalendarHorizonStart = HorizonStart.ToDateTime(TimeOnly.MinValue),
                CalendarHorizonEnd = HorizonEnd.ToDateTime(TimeOnly.MinValue), RowVersion = [4]
            };
            extOp.Machines.Add(extMachine);
            extStep.Operations.Add(extOp);
            extOrder.RouteSteps.Add(extStep);
            extOrder.Operations.Add(extOp);
            db.ProductionWorkOrders.Add(extOrder);
            await db.SaveChangesAsync();

            db.ProductionMachineScheduleAllocations.Add(new ProductionMachineScheduleAllocation
            {
                CompanyCode = "DEMO", BranchCode = branchCode, MachineCode = "MC1",
                WorkOrderId = extOrder.Uid, WorkOrderOperationId = extOp.Uid, WorkOrderMachineId = extMachine.Uid,
                ScheduleRevision = 0, FragmentNo = 1, StartDateTime = start, EndDateTime = end,
                ScheduleSourceHash = sourceHash, CreatedDate = new DateTime(2026, 10, 31), CreatedBy = "test"
            });
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = ON;");
        }

        public async Task SeedFrozenMaterialAndCostLayerAsync(long operationId)
        {
            await using var db = Factory.CreateDbContext();
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF;");
            var op = await db.ProductionWorkOrderOperations.SingleAsync(x => x.Uid == operationId);
            db.ProductionWorkOrderMaterials.Add(new ProductionWorkOrderMaterial
            {
                WorkOrderId = op.WorkOrderId!.Value,
                WorkOrderOperationId = op.Uid,
                LineNo = 1,
                ComponentCode = "RM-FROZEN",
                SupplySource = PrMaterialSupplySources.Purchased,
                RequiredQty = 100m,
                RequiredUom = "KG",
                RequiredBaseQty = 100m,
                BaseUom = "KG",
                ConversionFactorToBase = 1m
            });
            db.StockFifoLayers.Add(new StockFifoLayer
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                ItemCode = "RM-FROZEN",
                BaseUom = "KG",
                OriginValuationFactId = 1,
                OriginStockPostingId = 1,
                ReceiptEffectiveAt = new DateTime(2026, 10, 1),
                OriginalQty = 500m,
                RemainingQty = 500m,
                OriginalValue = 6172.80m,
                RemainingValue = 6172.80m,
                CurrentUnitCost = 12.3456m,
                SourceDocumentType = "GRN",
                SourceDocumentNo = "GRN-001",
                WarehouseCode = "SITE",
                Status = StockFifoLayerStatuses.Open
            });
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = ON;");
        }

        public async Task BackfillSegmentsAsync()
        {
            var access = new Mock<IAccessRightService>();
            access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            var backfill = new MachineScheduleSegmentBackfillService(
                Factory, InventoryTenantTestHelper.CreateTenantContext(branch: BranchCode), access.Object);
            var preview = await backfill.PreviewAsync();
            Assert.True(preview.Succeeded, preview.Message);
            var apply = await backfill.ApplyAsync(preview.Data!.PreviewToken);
            Assert.True(apply.Succeeded, apply.Message);
        }

        public async Task<MachineScheduleMultiSlotRequest> BuildRequestAsync(
            long workOrderId,
            long operationId,
            long machineId,
            IReadOnlyList<MachineScheduleMultiSlotInput> slots,
            IReadOnlyList<Guid>? removePinSlotKeys = null,
            bool includeRestartSetup = true)
        {
            await using var db = Factory.CreateDbContext();
            var order = await db.ProductionWorkOrders.AsNoTracking().SingleAsync(x => x.Uid == workOrderId);
            var machine = await db.ProductionWorkOrderMachines.AsNoTracking().SingleAsync(x => x.Uid == machineId);
            return new MachineScheduleMultiSlotRequest
            {
                WorkOrderId = workOrderId,
                OperationId = operationId,
                WorkOrderMachineId = machineId,
                MachineCode = machine.MachineCode,
                ExpectedWorkOrderScheduleRevision = order.ScheduleRevision,
                ExpectedWorkOrderRowVersion = order.RowVersion,
                ExpectedMachineScheduleRevision = machine.ScheduleRevision,
                ExpectedMachineRowVersion = machine.RowVersion,
                IncludeRestartSetup = includeRestartSetup,
                Reason = "Test multi-slot planning",
                Slots = slots,
                RemovePinKeys = removePinSlotKeys ?? []
            };
        }

        public async Task<List<ProductionMachineScheduleSegment>> GetCurrentSegmentsAsync(long machineId)
        {
            await using var db = Factory.CreateDbContext();
            var currentSetId = await db.ProductionMachineScheduleSegmentSets.AsNoTracking()
                .Where(s => s.WorkOrderMachineId == machineId && s.IsCurrent)
                .Select(s => s.Uid)
                .SingleAsync();
            return await db.ProductionMachineScheduleSegments.AsNoTracking()
                .Where(s => s.WorkOrderMachineId == machineId && s.SegmentSetId == currentSetId)
                .OrderBy(s => s.PlannedStartDateTime)
                .ToListAsync();
        }

        public async Task<ProductionMachineScheduleSegment> GetCurrentSegmentByPinKeyAsync(long machineId, Guid pinKey)
        {
            var segments = await GetCurrentSegmentsAsync(machineId);
            return segments.Single(s => s.PinSlotKey == pinKey);
        }

        public async Task<List<ProductionMachineScheduleAllocation>> GetSegmentAllocationsAsync(long segmentId)
        {
            await using var db = Factory.CreateDbContext();
            return await (from l in db.ProductionMachineScheduleAllocationSegments.AsNoTracking()
                          join a in db.ProductionMachineScheduleAllocations.AsNoTracking() on l.AllocationId equals a.Uid
                          where l.SegmentId == segmentId
                          orderby a.StartDateTime
                          select a).ToListAsync();
        }

        public async Task<string> CaptureScheduleStateAsync()
        {
            await using var db = Factory.CreateDbContext();
            var orders = await db.ProductionWorkOrders.AsNoTracking().OrderBy(x => x.Uid)
                .Select(x => $"{x.Uid}:{x.ScheduleRevision}:{x.PlannedStartDateTime:O}:{x.PlannedCompletionDateTime:O}")
                .ToListAsync();
            var sets = await db.ProductionMachineScheduleSegmentSets.AsNoTracking().OrderBy(x => x.Uid)
                .Select(x => $"{x.Uid}:{x.WorkOrderMachineId}:{x.IsCurrent}:{x.MachineScheduleRevision}")
                .ToListAsync();
            var segs = await db.ProductionMachineScheduleSegments.AsNoTracking().OrderBy(x => x.Uid)
                .Select(x => $"{x.Uid}:{x.SegmentSetId}:{x.PinPolicy}:{x.PinSlotKey}:{x.PlannedOutputQty}:{x.PlannedStartDateTime:O}:{x.PlannedCompletionDateTime:O}")
                .ToListAsync();
            var allocs = await db.ProductionMachineScheduleAllocations.AsNoTracking().OrderBy(x => x.Uid)
                .Select(x => $"{x.Uid}:{x.WorkOrderMachineId}:{x.StartDateTime:O}:{x.EndDateTime:O}")
                .ToListAsync();
            var audits = await db.ProductionAuditEvents.AsNoTracking().CountAsync();
            return string.Join("|", [.. orders, "SETS", .. sets, "SEGS", .. segs, "ALLOCS", .. allocs, $"AUDITS:{audits}"]);
        }

        public MachineScheduleAdvancedPlanningService CreateAdvancedService(bool pinSchemaReady = true)
        {
            var access = new Mock<IAccessRightService>();
            access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            var settings = new Mock<IAppSettingService>();
            settings.Setup(x => x.GetFlagAsync(
                    AppSettingModules.Planning,
                    AppSettingCatalogue.PlanningKeys.MachineScheduleSegmentWriteEnabled,
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            var readiness = new Mock<IMachineSchedulePlannerReadinessService>();
            readiness.Setup(x => x.GetReadinessAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new MachineSchedulePlannerReadiness
                {
                    IsWriteReady = true,
                    WriteSettingEnabled = true,
                    SegmentWriteSettingEnabled = true,
                    AllocationSchemaReady = true,
                    PinSchemaReady = pinSchemaReady,
                    ActiveAllocationBackfillComplete = true
                });
            return new MachineScheduleAdvancedPlanningService(
                Factory,
                InventoryTenantTestHelper.CreateTenantContext(branch: BranchCode),
                access.Object,
                settings.Object,
                readiness.Object,
                _calendars,
                new AlwaysOpenWorkOrderCalendarProvider(),
                new ProductionMachineCapacityService(Factory),
                new IvUomConversionService(Factory));
        }

        public MachineScheduleRescheduleService CreateRescheduleService()
        {
            var access = new Mock<IAccessRightService>();
            access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            var readiness = new Mock<IMachineSchedulePlannerReadinessService>();
            readiness.Setup(x => x.GetReadinessAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new MachineSchedulePlannerReadiness
                {
                    IsWriteReady = true,
                    WriteSettingEnabled = true,
                    SegmentWriteSettingEnabled = true,
                    AllocationSchemaReady = true,
                    PinSchemaReady = true,
                    ActiveAllocationBackfillComplete = true
                });
            return new MachineScheduleRescheduleService(
                Factory,
                InventoryTenantTestHelper.CreateTenantContext(branch: BranchCode),
                access.Object,
                readiness.Object,
                _calendars,
                new AlwaysOpenWorkOrderCalendarProvider(),
                new ProductionMachineCapacityService(Factory));
        }

        public MachineSchedulePlannerService CreatePlannerService()
        {
            var access = new Mock<IAccessRightService>();
            access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            var readiness = new Mock<IMachineSchedulePlannerReadinessService>();
            readiness.Setup(x => x.GetReadinessAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new MachineSchedulePlannerReadiness
                {
                    IsWriteReady = true,
                    WriteSettingEnabled = true,
                    SegmentWriteSettingEnabled = true,
                    AllocationSchemaReady = true,
                    PinSchemaReady = true,
                    ActiveAllocationBackfillComplete = true
                });
            return new MachineSchedulePlannerService(
                Factory, InventoryTenantTestHelper.CreateTenantContext(branch: BranchCode), access.Object, readiness.Object);
        }

        public ProductionWorkOrderService CreateWorkOrderService()
        {
            var access = new Mock<IAccessRightService>();
            access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            var tenant = InventoryTenantTestHelper.CreateTenantContext(branch: BranchCode);
            var runningNumbers = new Mock<IRunningNumberService>();
            var bomExplosion = new BomExplosionService(Factory, tenant, access.Object);
            var snapshotBuilder = new Mock<IWorkOrderSnapshotBuilder>();
            var quantities = new Mock<IWorkOrderQuantityCalculator>();
            var scheduler = new Mock<IWorkOrderScheduleCalculator>();
            var readiness = new Mock<IWorkOrderReadinessValidator>();
            return new ProductionWorkOrderService(
                Factory,
                tenant,
                access.Object,
                runningNumbers.Object,
                bomExplosion,
                _calendars,
                snapshotBuilder.Object,
                quantities.Object,
                scheduler.Object,
                readiness.Object,
                Options.Create(new ProductionWorkOrderOptions()),
                new FixedCurrentDateService(new DateTime(2026, 10, 1, 12, 0, 0)),
                capacity: new ProductionMachineCapacityService(Factory));
        }

        private static List<(DateTime Start, DateTime End)> SplitShiftFragments(DateTime start, DateTime end)
        {
            var result = new List<(DateTime Start, DateTime End)>();
            for (var d = start.Date; d <= end.Date; d = d.AddDays(1))
            {
                if (d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
                    continue;
                var amStart = d.AddHours(8) > start ? d.AddHours(8) : start;
                var amEnd = d.AddHours(12) < end ? d.AddHours(12) : end;
                if (amStart < amEnd)
                    result.Add((amStart, amEnd));
                var pmStart = d.AddHours(13) > start ? d.AddHours(13) : start;
                var pmEnd = d.AddHours(17) < end ? d.AddHours(17) : end;
                if (pmStart < pmEnd)
                    result.Add((pmStart, pmEnd));
            }
            return result;
        }

        public async Task<string> CaptureScheduleStateForMachineAsync(string machineCode)
        {
            await using var db = Factory.CreateDbContext();
            var machineIds = await db.ProductionWorkOrderMachines.AsNoTracking()
                .Where(x => x.MachineCode == machineCode)
                .Select(x => x.Uid)
                .ToListAsync();
            var orderIds = await db.ProductionWorkOrderMachines.AsNoTracking()
                .Where(x => x.MachineCode == machineCode && x.Operation != null && x.Operation.WorkOrderId != null)
                .Select(x => x.Operation!.WorkOrderId!.Value)
                .Distinct()
                .ToListAsync();
            var orders = await db.ProductionWorkOrders.AsNoTracking()
                .Where(x => orderIds.Contains(x.Uid))
                .OrderBy(x => x.Uid)
                .Select(x => $"{x.Uid}:{x.ScheduleRevision}:{x.PlannedStartDateTime:O}:{x.PlannedCompletionDateTime:O}")
                .ToListAsync();
            var sets = await db.ProductionMachineScheduleSegmentSets.AsNoTracking()
                .Where(x => machineIds.Contains(x.WorkOrderMachineId))
                .OrderBy(x => x.Uid)
                .Select(x => $"{x.Uid}:{x.WorkOrderMachineId}:{x.IsCurrent}:{x.MachineScheduleRevision}")
                .ToListAsync();
            var segs = await db.ProductionMachineScheduleSegments.AsNoTracking()
                .Where(x => machineIds.Contains(x.WorkOrderMachineId))
                .OrderBy(x => x.Uid)
                .Select(x => $"{x.Uid}:{x.SegmentSetId}:{x.PinPolicy}:{x.PinSlotKey}:{x.PlannedOutputQty}:{x.PlannedStartDateTime:O}:{x.PlannedCompletionDateTime:O}")
                .ToListAsync();
            var allocs = await db.ProductionMachineScheduleAllocations.AsNoTracking()
                .Where(x => machineIds.Contains(x.WorkOrderMachineId))
                .OrderBy(x => x.Uid)
                .Select(x => $"{x.Uid}:{x.WorkOrderMachineId}:{x.StartDateTime:O}:{x.EndDateTime:O}")
                .ToListAsync();
            var audits = await db.ProductionAuditEvents.AsNoTracking()
                .CountAsync(x => orderIds.Contains(x.WorkOrderId));
            return string.Join("|", [.. orders, "SETS", .. sets, "SEGS", .. segs, "ALLOCS", .. allocs, $"AUDITS:{audits}"]);
        }

        public ValueTask DisposeAsync() => _connection?.DisposeAsync() ?? ValueTask.CompletedTask;
    }
}
