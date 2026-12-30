using ErpWeb.Core.Inventory;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Production;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Production;

/// <summary>Separates the retained original requirement from the approved replacement portion.</summary>
public static class WorkOrderMaterialRequirementResolver
{
    internal const string ChangeType = "REMAINING_MATERIAL";
    internal const string RestoreType = "RESTORE_MATERIAL";

    internal static Task<bool> WouldAffectCutoverAsync(AppDbContext db, long workOrderId, long materialId,
        CancellationToken cancellationToken) => db.ProductionChangeOrderLines.AsNoTracking().AnyAsync(line =>
            line.ChangeType == ChangeType && line.ChangeOrder!.WorkOrderId == workOrderId
            && line.ChangeOrder.Status == ProductionChangeOrderStatuses.Applied
            && (line.ReplacementMaterialId == materialId || line.ReplacementMaterialId.HasValue
                && !db.ProductionChangeOrderLines.Any(restoration => restoration.ChangeType == RestoreType
                    && restoration.TargetUid == line.TargetUid && restoration.ChangeOrder!.WorkOrderId == workOrderId
                    && restoration.ChangeOrder.Status == ProductionChangeOrderStatuses.Applied)
                && (from material in db.ProductionWorkOrderMaterials
                    join replacement in db.ProductionWorkOrderMaterials on material.WorkOrderOperationId equals replacement.WorkOrderOperationId
                    where material.Uid == materialId && material.WorkOrderId == workOrderId && material.WorkOrderOperationId.HasValue
                        && replacement.Uid == line.ReplacementMaterialId && replacement.WorkOrderId == workOrderId
                    select material.Uid).Any()), cancellationToken);

    internal static async Task<OperationMaterialRequirements> LoadAsync(AppDbContext db,
        ProductionWorkOrderOperation operation, CancellationToken cancellationToken)
    {
        var materials = await db.ProductionWorkOrderMaterials.AsNoTracking()
            .Where(material => material.WorkOrderOperationId == operation.Uid).ToListAsync(cancellationToken);
        return await LoadAsync(db, operation, materials, cancellationToken);
    }

    internal static async Task<OperationMaterialRequirements> LoadAsync(AppDbContext db,
        ProductionWorkOrderOperation operation, IReadOnlyCollection<ProductionWorkOrderMaterial> materials,
        CancellationToken cancellationToken)
    {
        if (operation.WorkOrderId is not long orderId || materials.Count == 0)
            return OperationMaterialRequirements.Unchanged;
        var byId = materials.ToDictionary(material => material.Uid);
        var materialIds = byId.Keys.ToArray();
        var changes = await db.ProductionChangeOrderLines.AsNoTracking()
            .Where(line => (line.ChangeType == ChangeType || line.ChangeType == RestoreType) && line.ChangeOrder!.WorkOrderId == orderId
                && line.ChangeOrder.Status == ProductionChangeOrderStatuses.Applied
                && (line.TargetUid.HasValue && materialIds.Contains(line.TargetUid.Value)
                    || line.ReplacementMaterialId.HasValue && materialIds.Contains(line.ReplacementMaterialId.Value)))
            .Select(line => new { line.ChangeType, line.TargetUid, line.ReplacementMaterialId, line.RetainedRequiredQty, line.ChangeOrder!.EffectiveDate,
                line.ReplacementRequiredQty, line.CutoverOutputQty }).ToListAsync(cancellationToken);
        if (changes.Count == 0)
            return OperationMaterialRequirements.Unchanged;

        var portions = new Dictionary<long, MaterialRequirementPortion>();
        var restored = changes.Where(change => change.ChangeType == RestoreType).Select(change => change.TargetUid).ToHashSet();
        DateTime? activeDate = null;
        foreach (var change in changes.Where(change => change.ChangeType == ChangeType))
        {
            if (change.TargetUid is not long sourceId || change.ReplacementMaterialId is not long replacementId
                || sourceId == replacementId || !byId.TryGetValue(sourceId, out var originalMaterial)
                || !byId.TryGetValue(replacementId, out var replacementMaterial)
                || originalMaterial.WorkOrderId != orderId || replacementMaterial.WorkOrderId != orderId
                || originalMaterial.WorkOrderOperationId != operation.Uid || replacementMaterial.WorkOrderOperationId != operation.Uid
                || change.EffectiveDate is null || change.CutoverOutputQty is not decimal cutover
                || cutover <= 0m || cutover >= operation.PlannedOutputQty
                || change.RetainedRequiredQty is not decimal retained || retained <= 0m
                || retained != IvQty.Round(originalMaterial.RequiredQty * cutover / operation.PlannedOutputQty)
                || change.ReplacementRequiredQty is not decimal replacement || replacement <= 0m
                || replacement != replacementMaterial.RequiredQty)
                throw new InvalidOperationException("The applied material cutover is incomplete or overlaps another change on this operation.");
            var wasRestored = restored.Contains(sourceId);
            if (!portions.TryAdd(replacementId, new(cutover, operation.PlannedOutputQty, wasRestored ? 0m : replacement))
                || !wasRestored && !portions.TryAdd(sourceId, new(0m, cutover, retained)))
                throw new InvalidOperationException("Multiple applied material cutovers affect the same material.");
            if (!wasRestored && (activeDate is null || change.EffectiveDate > activeDate))
                activeDate = change.EffectiveDate;
        }
        return new OperationMaterialRequirements(portions, activeDate);
    }
    public static string? ValidateCutover(decimal plannedOutput, decimal processedOutput, decimal postedIssueBasis,
        decimal originalRequired, decimal originalRequiredBase, decimal originalFactor,
        ProductionMaterialExecutionTotals facts, out decimal cutover)
    {
        cutover = 0m;
        if (plannedOutput <= 0m || originalRequired <= 0m || originalRequiredBase <= 0m || originalFactor <= 0m)
            return "The original material has no valid frozen output and unit basis.";
        if (facts.NetActiveAdjustmentQty != 0m || facts.NetActiveAdjustmentBaseQty != 0m)
            return "Material adjustments must be reconciled before selecting a replacement.";
        var supply = facts.EffectiveSupplyQty;
        var supplyBase = facts.EffectiveSupplyBaseQty;
        if (supply <= 0m || supplyBase <= 0m)
            return "The original material has no issued balance to retain.";
        if (supply >= originalRequired || supplyBase >= originalRequiredBase)
            return "The original material has no outstanding supply requirement to replace.";
        if (processedOutput < 0m || processedOutput >= plannedOutput)
            return "The operation has no valid remaining output basis.";

        var boundary = IvQty.Round(plannedOutput * supply / originalRequired);
        if (boundary <= 0m || boundary >= plannedOutput || boundary != postedIssueBasis || processedOutput > boundary)
            return "Issued material and the posted operation basis do not agree on a cutover quantity.";
        var standardConsumed = ResolveInterval(0m, processedOutput, 0m, plannedOutput, originalRequired);
        if (IvQty.Round(originalRequired * boundary / plannedOutput) != supply
            || IvQty.Round(supply * originalFactor) != supplyBase
            || IvQty.Round(originalRequired * originalFactor) != originalRequiredBase
            || standardConsumed != facts.EffectiveConsumedQty
            || IvQty.Round(standardConsumed * originalFactor) != facts.EffectiveConsumedBaseQty)
            return "Original supply and consumption do not reconcile to the frozen standard in both units.";

        cutover = boundary;
        return null;
    }

    /// <summary>Uses rounded cumulative quantities so consecutive documents allocate the exact portion once.</summary>
    public static decimal ResolveInterval(decimal outputBefore, decimal outputAfter,
        decimal portionStart, decimal portionEnd, decimal portionRequirement)
    {
        if (portionStart < 0m || portionEnd <= portionStart || portionRequirement < 0m)
            throw new ArgumentOutOfRangeException(nameof(portionEnd), "The material requirement portion is invalid.");
        if (outputBefore < 0m || outputAfter < outputBefore)
            throw new ArgumentOutOfRangeException(nameof(outputAfter), "The output interval is invalid.");

        decimal RequirementThrough(decimal quantity)
        {
            var elapsed = Math.Clamp(quantity, portionStart, portionEnd) - portionStart;
            return IvQty.Round(portionRequirement * elapsed / (portionEnd - portionStart));
        }

        return RequirementThrough(outputAfter) - RequirementThrough(outputBefore);
    }
}

internal sealed record MaterialRequirementPortion(decimal Start, decimal End, decimal RequiredQty);

internal sealed class OperationMaterialRequirements(IReadOnlyDictionary<long, MaterialRequirementPortion> portions,
    DateTime? effectiveDate = null)
{
    public static OperationMaterialRequirements Unchanged { get; } = new(new Dictionary<long, MaterialRequirementPortion>());

    public bool HasActiveCutover => effectiveDate.HasValue;

    public decimal EffectiveQty(ProductionWorkOrderMaterial material) =>
        portions.GetValueOrDefault(material.Uid)?.RequiredQty ?? material.RequiredQty;

    public bool IsAffected(long materialId) => portions.ContainsKey(materialId);

    public bool IsReplacement(long materialId) => portions.TryGetValue(materialId, out var portion) && portion.Start > 0m;

    public bool TryGetPortionQty(long materialId, out decimal quantity)
    {
        var portion = portions.GetValueOrDefault(materialId);
        quantity = portion?.RequiredQty ?? 0m;
        return portion is not null;
    }

    public bool HasChanges => portions.Count > 0;

    public bool IsBeforeCutover(DateTime date) => effectiveDate is { } boundary && date < boundary;

    public decimal IssueCap(ProductionWorkOrderMaterial material) => IsAffected(material.Uid) && !IsReplacement(material.Uid)
        ? EffectiveQty(material)
        : ProductionMaterialExecutionCalc.MaxAllowedNetIssue(EffectiveQty(material), material.Tolerance);

    public decimal IssueStandardQty(ProductionWorkOrderMaterial material, ProductionWorkOrderOperation operation,
        decimal basisBefore, decimal basisDelta) => IssueStandardQty(material.Uid, material.RequiredQty,
            operation.PlannedOutputQty, basisBefore, basisDelta);

    public decimal IssueStandardQty(long materialId, decimal requiredQty, decimal plannedOutputQty,
        decimal basisBefore, decimal basisDelta) => portions.TryGetValue(materialId, out var portion)
        ? WorkOrderMaterialRequirementResolver.ResolveInterval(basisBefore, basisBefore + basisDelta,
            portion.Start, portion.End, portion.RequiredQty)
        : ProductionMaterialExecutionCalc.RequestedForProductionQty(requiredQty, plannedOutputQty, basisDelta);

    public decimal StandardQty(ProductionWorkOrderMaterial material, ProductionWorkOrderOperation operation,
        decimal outputBefore, decimal outputThisDocument) => portions.TryGetValue(material.Uid, out var portion)
        ? WorkOrderMaterialRequirementResolver.ResolveInterval(outputBefore, outputBefore + outputThisDocument,
            portion.Start, portion.End, portion.RequiredQty)
        : ProductionMaterialExecutionCalc.DailyProductionStandardQty(material.RequiredQty, operation.PlannedOutputQty, outputThisDocument);
}
