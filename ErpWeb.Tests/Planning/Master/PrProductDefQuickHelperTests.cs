using ErpWeb.Core.Inventory;
using ErpWeb.Core.Planning;
using ErpWeb.Model.Entities.Planning;
using ErpWeb.UI.Planning.Masters;

namespace ErpWeb.Tests.Planning.Master;

[Trait(TestCategories.Name, TestCategories.Planning)]
public sealed class PrProductDefQuickHelperTests
{
    [Fact]
    public void CloneForTargetProduct_remaps_keys_retargets_terminal_output_and_preserves_wip_output()
    {
        var stage1Key = Guid.NewGuid();
        var stage2Key = Guid.NewGuid();
        var op1Key = Guid.NewGuid();
        var op2Key = Guid.NewGuid();

        var source = new PrProductDefEditVm
        {
            ProdCode = "FG_SRC",
            ProdDesc = "Source Finished",
            StdUom = "PCS",
            BaseQty = 100m,
            BaseUom = "PCS",
            DefinitionCode = PrProductDefinitionCodes.Standard,
            DefinitionName = "Standard",
            BomHdrId = 99,
            Version = 3,
            Status = PrBomStatuses.Active,
            Operations =
            [
                new PrProductDefOperationVm
                {
                    Uid = 10,
                    OperationKey = op1Key,
                    RouteStepKey = stage1Key,
                    WorkCentreCode = "WC1",
                    OutputItemCode = "WIP01",
                    OutputItemDescription = "Intermediate WIP",
                    OutputUom = "KG",
                    CentralSequence = 10,
                    OutputBaseQty = 50m,
                    OperationCode = "MIX",
                    ProcessSequence = 10,
                    ProcessType = PrProcessTypes.Machine,
                    IsFinalOperation = true,
                    Machines =
                    [
                        new PrProductDefMachineVm
                        {
                            Uid = 20,
                            MachineCode = "M1",
                            OutputPerCycle = 5m,
                            CycleSeconds = 30m,
                            MachineRatePerHour = 12m
                        }
                    ]
                },
                new PrProductDefOperationVm
                {
                    Uid = 11,
                    OperationKey = op2Key,
                    RouteStepKey = stage2Key,
                    WorkCentreCode = "WC2",
                    OutputItemCode = "FG_SRC",
                    OutputItemDescription = "Source Finished",
                    OutputUom = "PCS",
                    CentralSequence = 20,
                    OutputBaseQty = 100m,
                    OperationCode = "PACK",
                    ProcessSequence = 10,
                    ProcessType = PrProcessTypes.Manual,
                    StandardDurationMinutes = 25m,
                    IsFinalOperation = true
                }
            ],
            Lines =
            [
                new PrProductDefLineVm
                {
                    Uid = 30,
                    OperationKey = op1Key,
                    ICode = "RM01",
                    StdQty = 10m,
                    Warehouse = "WH01",
                    SupplySource = PrMaterialSupplySources.Purchased
                },
                new PrProductDefLineVm
                {
                    Uid = 31,
                    OperationKey = op2Key,
                    ICode = "WIP01",
                    StdQty = 50m,
                    Warehouse = "WH01",
                    SupplySource = PrMaterialSupplySources.InternalRouteWip,
                    ProducingRouteStepKey = stage1Key
                }
            ]
        };

        var target = new IvStockMasterLookupRow
        {
            ICode = "FG_NEW",
            IDesc = "New Finished",
            StdUom = "BOX",
            MfgType = PrMfgTypes.Buy
        };

        var copy = PrProductDefQuickHelper.CloneForTargetProduct(source, target, "LINE-B");

        Assert.Equal(0, copy.BomHdrId);
        Assert.Equal(1, copy.Version);
        Assert.Equal(PrBomStatuses.Draft, copy.Status);
        Assert.Equal("FG_NEW", copy.ProdCode);
        Assert.Equal("LINE-B", copy.DefinitionCode);
        Assert.Equal(2, copy.Operations.Count);
        Assert.Equal(2, copy.Lines.Count);

        var copiedStage1 = copy.Operations[0];
        var copiedStage2 = copy.Operations[1];
        Assert.Equal("WIP01", copiedStage1.OutputItemCode);
        Assert.Equal("FG_NEW", copiedStage2.OutputItemCode);
        Assert.Equal("BOX", copiedStage2.OutputUom);
        Assert.NotEqual(op1Key, copiedStage1.OperationKey);
        Assert.NotEqual(stage1Key, copiedStage1.RouteStepKey);
        Assert.Equal(0, copiedStage1.Uid);

        var copiedWipLine = Assert.Single(copy.Lines, x => x.ICode == "WIP01");
        Assert.Equal(copiedStage2.OperationKey, copiedWipLine.OperationKey);
        Assert.Equal(copiedStage1.RouteStepKey, copiedWipLine.ProducingRouteStepKey);
    }

    [Fact]
    public void NormalizeStageFinalFlag_keeps_exactly_one_final_operation_per_stage()
    {
        var op1 = new PrProductDefOperationVm
        {
            WorkCentreCode = "WC1", OutputItemCode = "FG1", ProcessSequence = 10, OperationCode = "CUT", IsFinalOperation = true
        };
        var op2 = new PrProductDefOperationVm
        {
            WorkCentreCode = "WC1", OutputItemCode = "FG1", ProcessSequence = 20, OperationCode = "PACK", IsFinalOperation = true
        };
        var ops = new List<PrProductDefOperationVm> { op1, op2 };

        PrProductDefQuickHelper.NormalizeStageFinalFlag(ops, "WC1", "FG1", op2);
        Assert.False(op1.IsFinalOperation);
        Assert.True(op2.IsFinalOperation);

        ops.Remove(op2);
        PrProductDefQuickHelper.NormalizeStageFinalFlag(ops, "WC1", "FG1");
        Assert.True(op1.IsFinalOperation);
    }

    [Fact]
    public void EvaluateReadiness_treats_operator_as_optional_and_flags_missing_cycle_time()
    {
        var opKey = Guid.NewGuid();
        var model = new PrProductDefEditVm
        {
            ProdCode = "FG01",
            BaseQty = 10m,
            Operations =
            [
                new PrProductDefOperationVm
                {
                    OperationKey = opKey,
                    WorkCentreCode = "WC1",
                    OutputItemCode = "FG01",
                    CentralSequence = 10,
                    ProcessSequence = 10,
                    OperationCode = "CUT",
                    ProcessType = PrProcessTypes.Machine,
                    IsFinalOperation = true,
                    Machines =
                    [
                        new PrProductDefMachineVm
                        {
                            MachineCode = "M1",
                            OutputPerCycle = 1m,
                            CycleSeconds = 0m,
                            Labours = []
                        }
                    ]
                }
            ]
        };

        var zeroTimeIssues = PrProductDefQuickHelper.EvaluateReadiness(model);
        Assert.Single(zeroTimeIssues);
        Assert.Contains("cycle time", zeroTimeIssues[0].Message, StringComparison.OrdinalIgnoreCase);

        model.Operations[0].Machines[0].CycleSeconds = 30m;
        var readyIssues = PrProductDefQuickHelper.EvaluateReadiness(model);
        Assert.Empty(readyIssues);
    }
}
