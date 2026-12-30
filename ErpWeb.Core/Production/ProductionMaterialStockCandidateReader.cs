using ErpWeb.Core.Inventory;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Inventory;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Production;

internal readonly record struct ProductionMaterialStockKey(string Item, string Warehouse, string BaseUom)
{
    public static ProductionMaterialStockKey Create(string? item, string? warehouse, string? baseUom) =>
        new(Normalize(item), Normalize(warehouse), Normalize(baseUom));

    public bool IsComplete => Item.Length > 0 && Warehouse.Length > 0 && BaseUom.Length > 0;

    private static string Normalize(string? value) => value?.Trim().ToUpperInvariant() ?? string.Empty;
}

/// <summary>Shared read-only warehouse stock policy for work-order planning and material issue.</summary>
internal sealed class ProductionMaterialStockCandidateReader(
    IInventoryAsOfStockService asOfStock, IProductionMaterialIssueDraftReservationReader draftReservations)
{
    public async Task<Dictionary<ProductionMaterialStockKey, List<ProductionMaterialStockCandidate>>> ReadAsync(
        AppDbContext db,
        InventoryTenantScope scope,
        IEnumerable<ProductionMaterialStockKey> requested,
        DateTime asOf,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<int, decimal>? reservedBaseQtyByBalance = null,
        int? excludeInventoryBatchNo = null)
    {
        var keys = requested.Where(x => x.IsComplete).Distinct().ToArray();
        var candidates = keys.ToDictionary(x => x, _ => new List<ProductionMaterialStockCandidate>());
        if (keys.Length == 0 || string.IsNullOrWhiteSpace(scope.BranchCode)) return candidates;

        var items = keys.Select(x => x.Item).Distinct().ToArray();
        var warehouses = keys.Select(x => x.Warehouse).Distinct().ToArray();
        var keysByItemWarehouse = keys.ToLookup(x => (x.Item, x.Warehouse));
        var businessDate = asOf.Date;
        var rows = await db.IvBalLocs.AsNoTracking()
            .Where(x => x.CompanyCode == scope.CompanyCode && x.BranchCode == scope.BranchCode
                && items.Contains(x.ICode) && warehouses.Contains(x.WhCode)
                && x.IStatus == IvItemStatuses.Active && x.StdQty > 0m
                && x.StockMaster.IsActive && x.StockMaster.StockControl
                && (x.Warehouse == null || x.Warehouse.WarehouseType == null || x.Warehouse.WarehouseType.ToUpper() != "SUBCON")
                && (!x.StockMaster.LotControl
                    || (x.LotId != null && x.Lot != null && x.Lot.IsActive && x.LotNo != ""
                        && (x.Lot.ExpiryDate == null || x.Lot.ExpiryDate.Value.Date >= businessDate))))
            .Select(x => new
            {
                x.Id, x.ICode, x.WhCode, x.LocCode, x.LotId, x.LotNo, x.StdUom, x.TransDate, x.UnitPrice,
                x.StockMaster.LotControl,
                ExpiryDate = x.Lot == null ? null : x.Lot.ExpiryDate
            })
            .ToListAsync(cancellationToken);

        var matches = rows.SelectMany(row =>
        {
            var pile = ProductionMaterialStockKey.Create(row.ICode, row.WhCode, row.StdUom);
            return keysByItemWarehouse[(pile.Item, pile.Warehouse)]
                .Where(key => string.IsNullOrWhiteSpace(row.StdUom) || pile.BaseUom == key.BaseUom)
                .Select(key => (Key: key, Row: row));
        }).ToList();
        if (matches.Count == 0) return candidates;

        var balanceIds = matches.Select(x => x.Row.Id).Distinct().ToArray();
        var availability = await asOfStock.GetAsync(db, scope.CompanyCode, scope.BranchCode!, balanceIds, asOf, cancellationToken);
        var reservations = await draftReservations.GetReservedBaseQtyForBalancesAsync(
            db, scope.CompanyCode, scope.BranchCode!, balanceIds, asOf, excludeInventoryBatchNo, cancellationToken);

        // Preserve the material-issue picking order within each item, warehouse and base unit.
        foreach (var (key, row) in matches.OrderBy(x => x.Row.LotControl && x.Row.ExpiryDate is null ? 1 : 0)
                     .ThenBy(x => x.Row.LotControl ? x.Row.ExpiryDate : null)
                     .ThenBy(x => x.Row.TransDate)
                     .ThenBy(x => x.Row.LotControl ? x.Row.LotNo : string.Empty, StringComparer.Ordinal)
                     .ThenBy(x => x.Row.Id))
        {
            var stock = availability.GetValueOrDefault(row.Id);
            var otherDraft = stock is null ? 0m : reservations.GetValueOrDefault(row.Id);
            var thisDraft = stock is null || reservedBaseQtyByBalance is null
                ? 0m : IvQty.Round(Math.Max(reservedBaseQtyByBalance.GetValueOrDefault(row.Id), 0m));
            var usable = stock?.UsableBaseQty ?? 0m;
            var available = IvQty.Round(Math.Max(usable - otherDraft - thisDraft, 0m));
            candidates[key].Add(new ProductionMaterialStockCandidate
            {
                FromBalLocId = row.Id,
                Warehouse = row.WhCode,
                Location = row.LocCode,
                LotId = row.LotId,
                LotNo = row.LotNo,
                ExpiryDate = row.ExpiryDate,
                StockDate = row.TransDate,
                CurrentBaseQty = IvQty.Round(stock?.CurrentBaseQty ?? 0m),
                AsOfBaseQty = IvQty.Round(stock?.AsOfBaseQty ?? 0m),
                UsableBaseQty = IvQty.Round(usable),
                ReservedOtherDraftBaseQty = IvQty.Round(otherDraft),
                ReservedCurrentDocumentBaseQty = thisDraft,
                AvailableBaseQty = available,
                AvailableToAllocateBaseQty = available,
                LotControl = row.LotControl,
                BaseUom = key.BaseUom,
                UnitPrice = row.UnitPrice
            });
        }
        return candidates;
    }
}
