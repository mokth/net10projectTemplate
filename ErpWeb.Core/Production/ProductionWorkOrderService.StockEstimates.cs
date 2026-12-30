using ErpWeb.Core.Inventory;
using ErpWeb.Core.Inventory.Lifecycle;
using ErpWeb.Core.Menus;
using ErpWeb.Core.StockLedger;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Planning;
using ErpWeb.Model.Entities.Production;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Production;

public sealed partial class ProductionWorkOrderService
{
    private sealed record MaterialStockEstimate(decimal? AvailableQty, DateTime AsOf, bool SharesStock);

    public async Task<IvMasterOperationResult<ProductionWorkOrderStockEstimate>> GetReplacementStockEstimateAsync(
        string? itemCode, string? uom, string? warehouseCode, CancellationToken cancellationToken = default)
    {
        var auth = await AuthorizeAsync(PermissionCodes.Access, requireWriteScope: false, cancellationToken);
        if (auth.Error is { } error)
            return IvMasterOperationResult<ProductionWorkOrderStockEstimate>.Fail(error.Code, error.Message);

        var scope = auth.Scope!;
        var item = Normalize(itemCode);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var master = await db.IvStockMasters.AsNoTracking().FirstOrDefaultAsync(
            x => x.CompanyCode == scope.CompanyCode && x.ICode == item, cancellationToken);
        if (master is null || !master.StockControl
            || !ItemLifecyclePolicy.Default.AuthorizeDemand(master, item, ItemDemandIntent.NewDemand).Allowed)
        {
            return IvMasterOperationResult<ProductionWorkOrderStockEstimate>.Fail(
                IvMasterErrorCode.Validation, "Choose an active stock-controlled item.");
        }

        var warehouse = Normalize(warehouseCode) is { Length: > 0 } selectedWarehouse
            ? selectedWarehouse : Normalize(master.DefWarehouse);
        var unit = Normalize(uom) is { Length: > 0 } selectedUom ? selectedUom : Normalize(master.StdUom);
        var key = ProductionMaterialStockKey.Create(item, warehouse, master.StdUom);
        var asOf = _clock.Now;
        if (!key.IsComplete || !await db.IvWarehouses.AsNoTracking().AnyAsync(
                x => x.CompanyCode == scope.CompanyCode && x.BranchCode == scope.BranchCode
                    && x.WarehouseCode == warehouse && x.IsActive, cancellationToken))
        {
            return IvMasterOperationResult<ProductionWorkOrderStockEstimate>.Ok(new(warehouse, unit, null, asOf));
        }

        var factor = await ReadStockConversionFactorAsync(scope, key, unit, cancellationToken);
        var stock = factor.HasValue ? await ReadAvailableStockAsync(db, scope, [key], asOf, cancellationToken) : null;
        return IvMasterOperationResult<ProductionWorkOrderStockEstimate>.Ok(new(
            warehouse, unit, EstimateAvailableQty(stock, key, factor), asOf));
    }

    private async Task<IvMasterOperationResult<IReadOnlyList<ProductionWorkOrderMaterialAlternateVm>>> LoadBomMaterialAlternatesAsync(
        AppDbContext db, InventoryTenantScope scope, long? sourceBomHdrId, long? sourceOperationId,
        long? sourceBomLineId, string? alternateGroupCode, CancellationToken cancellationToken)
    {
        var group = PrBomAlternateGroups.Normalize(alternateGroupCode);
        if (sourceBomHdrId is null || sourceOperationId is null || group is null)
            return IvMasterOperationResult<IReadOnlyList<ProductionWorkOrderMaterialAlternateVm>>.Ok([]);

        var candidates = await db.PrDefBOMs.AsNoTracking()
            .Where(x => x.CompanyCode == scope.CompanyCode && x.BomHdrId == sourceBomHdrId
                && x.OperationId == sourceOperationId && (sourceBomLineId == null || x.Uid != sourceBomLineId))
            .OrderByDescending(x => x.BomDefault)
            .ThenBy(x => x.SeqNo)
            .ThenBy(x => x.ICode)
            .ToListAsync(cancellationToken);
        var matching = candidates.Where(x => PrBomAlternateGroups.Normalize(x.AlternateGroupCode) == group).ToList();
        if (matching.Count == 0)
            return IvMasterOperationResult<IReadOnlyList<ProductionWorkOrderMaterialAlternateVm>>.Ok([]);

        var itemCodes = matching.Select(x => Normalize(x.ICode)).Distinct().ToArray();
        var masters = await db.IvStockMasters.AsNoTracking()
            .Where(x => x.CompanyCode == scope.CompanyCode && itemCodes.Contains(x.ICode))
            .ToDictionaryAsync(x => Normalize(x.ICode), StringComparer.Ordinal, cancellationToken);
        var options = matching.Select(line =>
        {
            var item = Normalize(line.ICode);
            var master = masters.GetValueOrDefault(item);
            var warehouse = Normalize(line.Warehouse) is { Length: > 0 } wh ? wh : Normalize(master?.DefWarehouse);
            var key = ProductionMaterialStockKey.Create(item, warehouse, master?.StdUom);
            var supply = Normalize(line.SupplySource) is { Length: > 0 } value ? value : PrMaterialSupplySources.Purchased;
            var eligible = UsesWarehouseStock(supply) && master is { StockControl: true }
                && ItemLifecyclePolicy.Default.AuthorizeDemand(master, item, ItemDemandIntent.NewDemand).Allowed;
            return (Line: line, Key: key, Uom: Normalize(line.StdUom), Supply: supply, Eligible: eligible);
        }).ToList();

        var asOf = _clock.Now;
        var stock = await ReadAvailableStockAsync(db, scope,
            options.Where(x => x.Eligible).Select(x => x.Key), asOf, cancellationToken);
        var factors = new Dictionary<(ProductionMaterialStockKey, string), decimal?>();
        var alternates = new List<ProductionWorkOrderMaterialAlternateVm>(options.Count);
        foreach (var (line, key, unit, supply, eligible) in options)
        {
            decimal? available = null;
            if (eligible && stock.ContainsKey(key))
            {
                if (!factors.TryGetValue((key, unit), out var factor))
                {
                    factor = await ReadStockConversionFactorAsync(scope, key, unit, cancellationToken);
                    factors[(key, unit)] = factor;
                }
                available = EstimateAvailableQty(stock, key, factor);
            }
            alternates.Add(new ProductionWorkOrderMaterialAlternateVm
            {
                SourceBomLineId = line.Uid,
                ComponentCode = line.ICode,
                ComponentDescription = line.IName,
                BomDefault = line.BomDefault,
                AlternateGroupCode = group,
                ComponentQtyPerParent = line.StdQty,
                StandardUom = unit,
                SupplySource = supply,
                ComponentDefinitionCode = string.IsNullOrWhiteSpace(line.ComponentDefinitionCode)
                    ? null : PrProductDefinitionCodes.Normalize(line.ComponentDefinitionCode),
                WarehouseCode = key.Warehouse.Length == 0 ? null : key.Warehouse,
                CurrentAvailableQty = available,
                StockAvailabilityAsOf = eligible ? asOf : null
            });
        }
        return IvMasterOperationResult<IReadOnlyList<ProductionWorkOrderMaterialAlternateVm>>.Ok(alternates);
    }

    private async Task<ProductionWorkOrderDetail> MapDetailWithLiveStockAsync(
        AppDbContext db, InventoryTenantScope scope, ProductionWorkOrder entity, CancellationToken cancellationToken,
        IReadOnlyDictionary<long, ProductionMaterialExecutionTotals>? execution = null,
        InitialOverrideSources? overrideSources = null)
    {
        var canViewCost = await _accessRights.CanAsync(MenuCodes.PlanningWorkOrder, PermissionCodes.ViewCost, cancellationToken);
        var effectiveRequirements = new Dictionary<long, decimal>();
        var appliedSourceIds = new List<long>();
        if (entity.Uid > 0 && entity.Status != ProductionWorkOrderStatuses.Draft)
        {
            foreach (var operation in entity.Operations)
            {
                var materials = entity.Materials.Where(material => material.WorkOrderOperationId == operation.Uid).ToArray();
                var requirements = await WorkOrderMaterialRequirementResolver.LoadAsync(db, operation, materials, cancellationToken);
                foreach (var material in materials.Where(material => requirements.IsAffected(material.Uid)))
                {
                    effectiveRequirements[material.Uid] = requirements.EffectiveQty(material);
                    if (!requirements.IsReplacement(material.Uid))
                        appliedSourceIds.Add(material.Uid);
                }
            }
        }
        var lines = entity.Materials.Where(m => UsesWarehouseStock(m.SupplySource)).Select(m => (
            Material: m, Key: ProductionMaterialStockKey.Create(m.ComponentCode, m.WarehouseCode, m.BaseUom),
            Outstanding: execution?.GetValueOrDefault(m.Uid, ProductionMaterialExecutionTotals.Empty)
                .OutstandingQty(effectiveRequirements.GetValueOrDefault(m.Uid, m.RequiredQty))
                ?? ProductionWorkOrderCalc.OpenRequirementQty(effectiveRequirements.GetValueOrDefault(m.Uid, m.RequiredQty),
                    m.IssuedQty, m.ReturnedQty))).ToList();
        if (lines.Count == 0)
            return MapDetail(entity, execution, overrideSources: overrideSources, effectiveRequirements: effectiveRequirements,
                appliedRemainingMaterialSourceIds: appliedSourceIds, canViewCost: canViewCost);

        var asOf = _clock.Now;
        var stock = await ReadAvailableStockAsync(db, scope, lines
            .Where(x => x.Material.ConversionFactorToBase > 0m && !string.IsNullOrWhiteSpace(x.Material.RequiredUom))
            .Select(x => x.Key), asOf, cancellationToken);
        var shared = lines.Where(x => x.Key.IsComplete && x.Outstanding > 0m)
            .GroupBy(x => x.Key).Where(g => g.Skip(1).Any()).Select(g => g.Key).ToHashSet();
        var estimates = new Dictionary<ProductionWorkOrderMaterial, MaterialStockEstimate>(ReferenceEqualityComparer.Instance);
        foreach (var (material, key, outstanding) in lines)
        {
            var factor = string.IsNullOrWhiteSpace(material.RequiredUom) ? null : (decimal?)material.ConversionFactorToBase;
            estimates[material] = new MaterialStockEstimate(
                EstimateAvailableQty(stock, key, factor), asOf, outstanding > 0m && shared.Contains(key));
        }
        return MapDetail(entity, execution, estimates, overrideSources, effectiveRequirements, appliedSourceIds, canViewCost);
    }

    private async Task<Dictionary<ProductionMaterialStockKey, decimal>> ReadAvailableStockAsync(
        AppDbContext db, InventoryTenantScope scope, IEnumerable<ProductionMaterialStockKey> keys,
        DateTime asOf, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(scope.BranchCode)) return [];

        try
        {
            var stock = await _materialStock.ReadAsync(db, scope, keys, asOf, cancellationToken);
            return stock.ToDictionary(x => x.Key, x => IvQty.Round(x.Value.Sum(pile => pile.AvailableBaseQty)));
        }
        catch (StockLedgerException)
        {
            // Planning can continue when a strict as-of ledger estimate cannot be established.
            return [];
        }
    }

    private async Task<decimal?> ReadStockConversionFactorAsync(
        InventoryTenantScope scope, ProductionMaterialStockKey key, string unit, CancellationToken cancellationToken)
    {
        if (!key.IsComplete || unit.Length == 0) return null;

        var conversion = await _uom.ConvertAsync(scope.CompanyCode, key.Item, 1m, unit, key.BaseUom, cancellationToken);
        return conversion.Succeeded ? decimal.Round(conversion.Quantity, 8, MidpointRounding.AwayFromZero) : null;
    }

    private static decimal? EstimateAvailableQty(
        IReadOnlyDictionary<ProductionMaterialStockKey, decimal>? stock, ProductionMaterialStockKey key, decimal? factor) =>
        factor is > 0m && stock is not null && stock.TryGetValue(key, out var baseQty)
            ? ProductionMaterialExecutionCalc.IssueQtyForBaseQty(baseQty, factor.Value) : null;

    private static bool UsesWarehouseStock(string? supply) =>
        supply is PrMaterialSupplySources.Purchased or PrMaterialSupplySources.ExternalSupply;
}
