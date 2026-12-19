using ErpWeb.Core.Inventory;
using ErpWeb.Core.Planning;
using ErpWeb.Core.Production;
using ErpWeb.Model.Entities.Planning;

namespace ErpWeb.UI.Planning.Masters;

/// <summary>
/// Pure helper logic for the streamlined Production Setup (Quick) screen:
/// cloning an existing setup onto a new product, maintaining single-final-step invariants
/// per stage, and computing live readiness feedback before save/activation.
/// </summary>
public static class PrProductDefQuickHelper
{
    public sealed record QuickReadinessIssue(
        int TabIndex,
        Guid? OperationKey,
        Guid? StageKey,
        string Message);

    /// <summary>
    /// Creates an unsaved Draft copy of <paramref name="source"/> targeted at
    /// <paramref name="targetProduct"/> and <paramref name="targetDefinitionCode"/>.
    /// Fresh OperationKey and RouteStepKey identities are generated and re-wired on all
    /// copied material lines; stages outputting the source finished product are retargeted
    /// to the target product while intermediate WIP stage outputs are preserved.
    /// </summary>
    public static PrProductDefEditVm CloneForTargetProduct(
        PrProductDefEditVm source,
        IvStockMasterLookupRow targetProduct,
        string? targetDefinitionCode = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(targetProduct);

        var targetCode = targetProduct.ICode.Trim().ToUpperInvariant();
        var defCode = PrProductDefinitionCodes.Normalize(targetDefinitionCode);
        if (defCode.Length == 0)
        {
            defCode = PrProductDefinitionCodes.Standard;
        }

        var sourceProd = (source.ProdCode ?? string.Empty).Trim().ToUpperInvariant();
        var opKeyMap = new Dictionary<Guid, Guid>();
        var stageKeyMap = new Dictionary<Guid, Guid>();
        var groupKeyMap = new Dictionary<(string Wc, string Output, int Seq), Guid>();

        var clonedOps = new List<PrProductDefOperationVm>(source.Operations.Count);
        foreach (var op in source.Operations)
        {
            var newOpKey = Guid.NewGuid();
            opKeyMap[op.OperationKey] = newOpKey;

            var isTerminalOutput = string.Equals(op.OutputItemCode, sourceProd, StringComparison.OrdinalIgnoreCase);
            var mappedOutput = isTerminalOutput ? targetCode : op.OutputItemCode;
            var mappedOutputDesc = isTerminalOutput ? targetProduct.IDesc : op.OutputItemDescription;
            var mappedOutputUom = isTerminalOutput ? targetProduct.StdUom : op.OutputUom;

            Guid newStageKey;
            if (op.RouteStepKey is { } oldStageKey && oldStageKey != Guid.Empty)
            {
                if (!stageKeyMap.TryGetValue(oldStageKey, out newStageKey))
                {
                    newStageKey = Guid.NewGuid();
                    stageKeyMap[oldStageKey] = newStageKey;
                }
            }
            else
            {
                var group = (
                    (op.WorkCentreCode ?? string.Empty).Trim().ToUpperInvariant(),
                    (mappedOutput ?? string.Empty).Trim().ToUpperInvariant(),
                    op.CentralSequence);
                if (!groupKeyMap.TryGetValue(group, out newStageKey))
                {
                    newStageKey = Guid.NewGuid();
                    groupKeyMap[group] = newStageKey;
                }
            }

            clonedOps.Add(new PrProductDefOperationVm
            {
                OperationKey = newOpKey,
                RouteStepKey = newStageKey,
                TempId = Guid.NewGuid().ToString("N"),
                WorkCentreCode = op.WorkCentreCode,
                WorkCentreDescription = op.WorkCentreDescription,
                OutputItemCode = mappedOutput,
                OutputItemDescription = mappedOutputDesc,
                CentralSequence = op.CentralSequence,
                OutputBaseQty = op.OutputBaseQty,
                OutputUom = mappedOutputUom,
                OperationCode = op.OperationCode,
                OperationDescription = op.OperationDescription,
                ProcessSequence = op.ProcessSequence,
                ProcessType = op.ProcessType,
                StandardDurationMinutes = op.StandardDurationMinutes,
                SetupLossQty = op.SetupLossQty,
                OperationLossQty = op.OperationLossQty,
                UtilitiesOverheadCostPerOutputUnit = op.UtilitiesOverheadCostPerOutputUnit,
                OtherCostPerOutputUnit = op.OtherCostPerOutputUnit,
                IsFinalOperation = op.IsFinalOperation,
                Remark = op.Remark,
                Machines = op.Machines.Select(m => new PrProductDefMachineVm
                {
                    TempId = Guid.NewGuid().ToString("N"),
                    MachineCode = m.MachineCode,
                    MachineDescription = m.MachineDescription,
                    ResourceSequence = m.ResourceSequence,
                    IsPrimary = m.IsPrimary,
                    Priority = m.Priority,
                    OutputPerCycle = m.OutputPerCycle,
                    CycleSeconds = m.CycleSeconds,
                    ConversionSeconds = m.ConversionSeconds,
                    SetupSeconds = m.SetupSeconds,
                    QueueSeconds = m.QueueSeconds,
                    MachineRatePerHour = m.MachineRatePerHour,
                    ParallelMachineCount = m.ParallelMachineCount,
                    Labours = m.Labours.Select(l => new PrProductDefLabourVm
                    {
                        TempId = Guid.NewGuid().ToString("N"),
                        LabourCode = l.LabourCode,
                        LabourDescription = l.LabourDescription,
                        CostPerOutputUnit = l.CostPerOutputUnit
                    }).ToList()
                }).ToList()
            });
        }

        var clonedLines = new List<PrProductDefLineVm>(source.Lines.Count);
        var seq = 0;
        foreach (var line in source.Lines.OrderBy(x => x.SeqNo).ThenBy(x => x.ICode))
        {
            if (string.Equals(line.ICode, targetCode, StringComparison.OrdinalIgnoreCase))
            {
                // Avoid copying a self-referencing component onto the target product.
                continue;
            }

            seq++;
            Guid? mappedOpKey = line.OperationKey is { } oldOp && opKeyMap.TryGetValue(oldOp, out var newOp)
                ? newOp
                : null;
            Guid? mappedProducerKey = line.ProducingRouteStepKey is { } oldProducer
                                      && stageKeyMap.TryGetValue(oldProducer, out var newProducer)
                ? newProducer
                : null;

            clonedLines.Add(new PrProductDefLineVm
            {
                TempId = $"C{seq}",
                OperationKey = mappedOpKey,
                ICode = line.ICode,
                IName = line.IName,
                StdQty = line.StdQty,
                StdUom = line.StdUom,
                SeqNo = seq,
                ScrapPercent = line.ScrapPercent,
                Warehouse = line.Warehouse,
                BomDefault = line.BomDefault,
                AlternateGroupCode = line.AlternateGroupCode,
                Tolerance = line.Tolerance,
                MfgType = line.MfgType,
                IssueMethod = line.IssueMethod,
                SupplySource = line.SupplySource,
                ComponentDefinitionCode = line.ComponentDefinitionCode,
                ProducingRouteStepKey = mappedProducerKey
            });
        }

        return new PrProductDefEditVm
        {
            ProdCode = targetCode,
            ProdDesc = targetProduct.IDesc,
            StdUom = targetProduct.StdUom,
            BaseUom = targetProduct.StdUom,
            MfgType = PrMfgTypes.Normalize(targetProduct.MfgType),
            IsActive = true,
            DefinitionCode = defCode,
            DefinitionName = defCode == PrProductDefinitionCodes.Standard
                ? PrProductDefinitionCodes.StandardName
                : source.DefinitionName,
            IsDefaultDefinition = false,
            BomHdrId = 0,
            Version = 1,
            Status = PrBomStatuses.Draft,
            BaseQty = source.BaseQty > 0m ? source.BaseQty : 1m,
            Prefix = source.Prefix,
            Remark = source.Remark,
            Operations = clonedOps,
            Lines = clonedLines
        };
    }

    /// <summary>
    /// Ensures that if <paramref name="preferredOperation"/> is marked final, no sibling operation
    /// in the same (WorkCentre, OutputItem) stage stays marked final; and if no operation in that
    /// stage is marked final, marks the highest-sequence operation final.
    /// </summary>
    public static void NormalizeStageFinalFlag(
        IList<PrProductDefOperationVm> operations,
        string workCentreCode,
        string outputItemCode,
        PrProductDefOperationVm? preferredFinal = null)
    {
        var key = PrProductDefCentreProjection.CentreKey.From(workCentreCode, outputItemCode);
        if (key.IsEmpty)
        {
            return;
        }

        var siblings = operations
            .Where(x => PrProductDefCentreProjection.KeysEqual(PrProductDefCentreProjection.CentreKey.From(x), key))
            .OrderBy(x => x.ProcessSequence)
            .ThenBy(x => x.OperationCode, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (siblings.Count == 0)
        {
            return;
        }

        if (preferredFinal is not null && preferredFinal.IsFinalOperation)
        {
            foreach (var op in siblings)
            {
                op.IsFinalOperation = ReferenceEquals(op, preferredFinal)
                    || op.OperationKey == preferredFinal.OperationKey;
            }
            return;
        }

        var finals = siblings.Where(x => x.IsFinalOperation).ToList();
        if (finals.Count == 0)
        {
            siblings[^1].IsFinalOperation = true;
        }
        else if (finals.Count > 1)
        {
            var keep = finals[^1];
            foreach (var op in siblings)
            {
                op.IsFinalOperation = ReferenceEquals(op, keep);
            }
        }
    }

    /// <summary>
    /// Evaluates activation readiness client-side so users see actionable checks before clicking Save.
    /// Operator is intentionally optional.
    /// </summary>
    public static IReadOnlyList<QuickReadinessIssue> EvaluateReadiness(PrProductDefEditVm model)
    {
        var issues = new List<QuickReadinessIssue>();
        if (string.IsNullOrWhiteSpace(model.ProdCode))
        {
            issues.Add(new QuickReadinessIssue(-1, null, null, "Choose a product code."));
        }

        if (model.BaseQty <= 0m)
        {
            issues.Add(new QuickReadinessIssue(-1, null, null, "Quantity to make must be greater than zero."));
        }

        if (model.Operations.Count == 0 && model.Lines.Count == 0)
        {
            issues.Add(new QuickReadinessIssue(0, null, null, "Add at least one work step or material."));
            return issues;
        }

        foreach (var stage in model.Operations.GroupBy(PrProductDefCentreProjection.CentreKey.From))
        {
            if (stage.Count(x => x.IsFinalOperation) != 1)
            {
                var first = stage.First();
                issues.Add(new QuickReadinessIssue(
                    0,
                    first.OperationKey,
                    first.RouteStepKey,
                    $"Stage {stage.Key.WorkCentreCode} ({stage.Key.OutputItemCode}) needs one step marked as last in stage."));
            }
        }

        foreach (var op in model.Operations)
        {
            var name = ProductionSetupText.CodeAndName(op.OperationCode, op.OperationDescription);
            var requiresMachine = op.ProcessType is PrProcessTypes.Machine or PrProcessTypes.Automated
                || (op.ProcessType == PrProcessTypes.Packing && op.Machines.Count > 0);
            var requiresDuration = PrProcessTypes.IsDurationBased(op.ProcessType)
                || (op.ProcessType == PrProcessTypes.Packing && op.Machines.Count == 0);

            if (requiresMachine)
            {
                if (op.Machines.Count == 0)
                {
                    issues.Add(new QuickReadinessIssue(0, op.OperationKey, op.RouteStepKey,
                        $"Work step {name} needs a machine."));
                }
                else
                {
                    var m = op.Machines[0];
                    if (m.OutputPerCycle <= 0m)
                    {
                        issues.Add(new QuickReadinessIssue(0, op.OperationKey, op.RouteStepKey,
                            $"Work step {name}: output per cycle must be greater than zero."));
                    }
                    else if (!ProductionMachineScheduleDuration.CanProducePositiveOneSlotDuration(
                                 m.SetupSeconds, m.ConversionSeconds, m.QueueSeconds, m.CycleSeconds))
                    {
                        issues.Add(new QuickReadinessIssue(0, op.OperationKey, op.RouteStepKey,
                            $"Work step {name}: enter a cycle time (seconds) greater than zero for machine {m.MachineCode}."));
                    }
                }
            }
            else if (requiresDuration && op.StandardDurationMinutes <= 0m)
            {
                issues.Add(new QuickReadinessIssue(0, op.OperationKey, op.RouteStepKey,
                    $"Work step {name}: enter time needed (minutes) greater than zero."));
            }
        }

        var availableProducers = model.Operations
            .Where(x => x.RouteStepKey is { } k && k != Guid.Empty)
            .GroupBy(x => x.RouteStepKey!.Value)
            .ToDictionary(g => g.Key, g => g.First().OutputItemCode);

        foreach (var line in model.Lines)
        {
            if (model.Operations.Count > 0 && line.OperationKey is null)
            {
                issues.Add(new QuickReadinessIssue(1, null, null,
                    $"Material {line.ICode} is not assigned to a work step."));
            }

            if (string.Equals(line.SupplySource, PrMaterialSupplySources.InternalRouteWip, StringComparison.Ordinal))
            {
                if (line.ProducingRouteStepKey is not { } producerKey
                    || !availableProducers.TryGetValue(producerKey, out var output)
                    || !string.Equals(output, line.ICode, StringComparison.OrdinalIgnoreCase))
                {
                    issues.Add(new QuickReadinessIssue(1, line.OperationKey, null,
                        $"Material {line.ICode}: choose the stage that produces it."));
                }
            }
            else if (string.Equals(line.SupplySource, PrMaterialSupplySources.SeparateProductDefinition, StringComparison.Ordinal)
                     && string.IsNullOrWhiteSpace(line.ComponentDefinitionCode))
            {
                issues.Add(new QuickReadinessIssue(1, line.OperationKey, null,
                    $"Material {line.ICode}: choose its production setup."));
            }
        }

        return issues;
    }
}
