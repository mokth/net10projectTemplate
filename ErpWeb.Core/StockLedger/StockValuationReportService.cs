using System.Globalization;
using ErpWeb.Core.Inventory;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.StockLedger;
using ErpWeb.Model.Repositories.Inventory;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.StockLedger;

/// <summary>
/// Builds the authoritative Inventory Valuation read model.
///
/// <para>
/// Reports start from the latest sealed valuation snapshot and include later-dated facts plus
/// earlier facts posted after its watermark. Without a snapshot, they read sealed facts directly.
/// Warehouse rows
/// are deterministic allocations of the branch/item financial pool; they are never treated as separate
/// FIFO accounting pools.
/// </para>
/// </summary>
public sealed class StockValuationReportService : IStockValuationReportService
{
    private const decimal QuantityTolerance = 0.000001m;

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IInventoryAsOfStockService _asOfStock;

    public StockValuationReportService(
        IDbContextFactory<AppDbContext> dbFactory,
        IInventoryAsOfStockService asOfStock)
    {
        _dbFactory = dbFactory;
        _asOfStock = asOfStock;
    }

    public async Task<StockValuationReportPage> SearchAsync(
        string companyCode,
        string branchCode,
        IvStockSummaryQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var built = await BuildAsync(companyCode, branchCode, query, cancellationToken);
        var rows = Sort(built.Rows, query).ToList();
        var total = rows.Count;
        var skip = Math.Max(0, query.Skip);
        var take = Math.Clamp(query.Take <= 0 ? 50 : query.Take, 1, 500);

        return new StockValuationReportPage
        {
            Rows = rows.Skip(skip).Take(take).ToArray(),
            TotalCount = total
        };
    }

    public async Task<StockValuationReportPage> ExportAsync(
        string companyCode,
        string branchCode,
        IvStockSummaryQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var built = await BuildAsync(companyCode, branchCode, query, cancellationToken);
        var rows = Sort(built.Rows, query).ToList();
        // The export endpoint applies its own 50,000-row limit. Match the operational
        // summary's bounded repository contract instead of the grid's 500-row page cap.
        var take = Math.Clamp(query.Take <= 0 ? 50 : query.Take, 1, 1_000_000);
        return new StockValuationReportPage
        {
            Rows = rows.Take(take).ToArray(),
            TotalCount = rows.Count
        };
    }

    public async Task<StockValuationReportSummary> SummariseAsync(
        string companyCode,
        string branchCode,
        IvStockSummaryQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var built = await BuildAsync(companyCode, branchCode, query, cancellationToken);
        return new StockValuationReportSummary
        {
            GroupCount = built.Rows.Count,
            ItemCount = built.ItemCount,
            PileCount = built.PileCount,
            ZeroQtyPileCount = built.ZeroQtyPileCount,
            TotalQty = built.TotalQty,
            TotalValue = built.TotalValue,
            UnresolvedCount = built.Rows.Count(x => !IsResolved(x.ValuationStatus))
        };
    }

    internal async Task<ExactItemValuationResult> BuildForExactItemAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        string exactItemCode,
        DateTime asOfDate,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        var item = Required(exactItemCode, nameof(exactItemCode));
        var query = new IvStockSummaryQuery
        {
            GroupBy = IvStockSummaryGroupBys.Item,
            ICode = item,
            AsOfDate = asOfDate.Date,
            IncludeZeroQty = true,
            IncludeInactive = true,
            IncludeNonStockControl = true
        };
        var built = await BuildCoreAsync(db, companyCode, branchCode, query, item, cancellationToken);
        return new ExactItemValuationResult(
            built.Rows,
            built.ExactItemRows,
            built.SnapshotProvenance);
    }

    private async Task<BuildResult> BuildAsync(
        string companyCode,
        string branchCode,
        IvStockSummaryQuery query,
        CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        return await BuildCoreAsync(db, companyCode, branchCode, query, exactItemCode: null, cancellationToken);
    }

    private async Task<BuildResult> BuildCoreAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        IvStockSummaryQuery query,
        string? exactItemCode,
        CancellationToken cancellationToken)
    {
        var company = Required(companyCode, nameof(companyCode));
        var branch = Required(branchCode, nameof(branchCode));
        var asOf = (query.AsOfDate ?? DateTime.Today).Date;
        var groupBy = IvStockSummaryGroupBys.Normalize(query.GroupBy);
        var methodFilter = NormalizeMethod(query.CostMethod);
        var exactItem = string.IsNullOrWhiteSpace(exactItemCode) ? null : exactItemCode.Trim();
        var normalizedExactItem = exactItem is null ? null : NormalizeCode(exactItem);
        var isSqlServer = db.Database.IsSqlServer();

        if (await StockValuationEpochGuard.HasUnresolvedCrossEpochAsync(db, company, branch, cancellationToken))
            throw new StockLedgerException(new(StockLedgerErrorCodes.LedgerMismatch,
                StockValuationEpochGuard.UnresolvedMessage));

        // Always verify the complete snapshot header + full line hash before taking any item's lines.
        var snapshot = await FindSnapshotAsync(db, company, branch, asOf, cancellationToken);
        var snapshotProvenance = snapshot is null
            ? null
            : new ValuationSnapshotProvenance(
                snapshot.Id,
                snapshot.PeriodKey,
                snapshot.Revision,
                snapshot.PostingSequenceWatermark,
                TryPeriodEnd(snapshot.PeriodKey));
        var pools = new Dictionary<PoolKey, PoolValue>();
        if (snapshot is not null)
        {
            // Reuse the already-verified snapshot.Lines instead of querying the lines table a second time.
            IEnumerable<StockValuationPeriodSnapshotLine> lines = snapshot.Lines;
            if (normalizedExactItem is not null)
            {
                lines = lines.Where(x => string.Equals(NormalizeCode(x.ItemCode), normalizedExactItem, StringComparison.OrdinalIgnoreCase));
            }
            foreach (var line in lines)
            {
                var key = new PoolKey(line.ItemCode, line.BaseUom, line.CostMethod);
                if (methodFilter is not null && !string.Equals(key.CostMethod, methodFilter, StringComparison.Ordinal))
                    continue;
                AddPool(pools, key, line.ClosingQty, line.ClosingValue, unresolved: false);
            }
        }

        var watermark = snapshot?.PostingSequenceWatermark ?? 0L;
        var exclusiveEnd = asOf.AddDays(1);
        var factQuery = db.StockValuationFacts.AsNoTracking()
            .Where(x => x.CompanyCode == company
                        && x.BranchCode == branch
                        && x.EffectiveAt < exclusiveEnd
                        && x.StockPosting!.SealedAtUtc != null);
        if (exactItem is not null)
        {
            factQuery = isSqlServer
                ? factQuery.Where(x => x.ItemCode == exactItem)
                : factQuery.Where(x => x.ItemCode.Trim().ToUpper() == normalizedExactItem);
        }
        if (snapshot is null)
        {
            factQuery = factQuery.Where(x => x.StockPosting!.PostingSequence > watermark);
        }
        else
        {
            // A snapshot includes only facts effective through its period end, even
            // when its watermark is higher than a later-dated posting's sequence.
            var snapshotEndExclusive = TryPeriodEnd(snapshot.PeriodKey)!.Value.AddDays(1);
            factQuery = factQuery.Where(x => x.EffectiveAt >= snapshotEndExclusive
                || x.StockPosting!.PostingSequence > watermark);
        }
        var facts = await factQuery
            .Select(x => new FactValue(
                x.ItemCode,
                x.BaseUom,
                x.CostMethod,
                x.Direction,
                x.BaseQty,
                x.CostAmount,
                x.ValuationStatus))
            .ToListAsync(cancellationToken);

        foreach (var fact in facts)
        {
            var key = new PoolKey(fact.ItemCode, fact.BaseUom, fact.CostMethod);
            if (methodFilter is not null && !string.Equals(key.CostMethod, methodFilter, StringComparison.Ordinal))
                continue;
            AddPool(
                pools,
                key,
                fact.BaseQty * fact.Direction,
                fact.CostAmount * fact.Direction,
                unresolved: fact.ValuationStatus is not (StockValuationStatuses.Valued or StockValuationStatuses.Reversed));
        }

        var physicalQuery = db.IvBalLocs.AsNoTracking()
            .Where(x => x.CompanyCode == company && x.BranchCode == branch);
        if (exactItem is not null)
        {
            physicalQuery = isSqlServer
                ? physicalQuery.Where(x => x.ICode == exactItem)
                : physicalQuery.Where(x => x.ICode.Trim().ToUpper() == normalizedExactItem);
        }
        var physical = await physicalQuery
            .Select(x => new PhysicalSlice(
                x.Id,
                x.ICode,
                x.WhCode,
                x.StdUom,
                x.IStatus,
                x.StockMaster.IDesc,
                x.StockMaster.IClassCode,
                x.StockMaster.StdUom,
                x.StockMaster.IsActive,
                x.StockMaster.StockControl,
                x.Warehouse.WarehouseDesc))
            .ToListAsync(cancellationToken);

        IReadOnlyList<ItemMeta> masters;
        if (exactItem is not null)
        {
            var masterQuery = db.IvStockMasters.AsNoTracking()
                .Where(x => x.CompanyCode == company);
            masterQuery = isSqlServer
                ? masterQuery.Where(x => x.ICode == exactItem)
                : masterQuery.Where(x => x.ICode.Trim().ToUpper() == normalizedExactItem);
            masters = await masterQuery
                .Select(x => new ItemMeta(
                    x.ICode,
                    x.IDesc,
                    x.IClassCode,
                    x.StdUom,
                    x.IsActive,
                    x.StockControl))
                .ToListAsync(cancellationToken);
        }
        else
        {
            var itemCodes = pools.Keys.Select(x => x.ItemCode).Concat(physical.Select(x => x.ItemCode))
                .Distinct(StringComparer.Ordinal).ToArray();
            masters = await db.IvStockMasters.AsNoTracking()
                .Where(x => x.CompanyCode == company && itemCodes.Contains(x.ICode))
                .Select(x => new ItemMeta(
                    x.ICode,
                    x.IDesc,
                    x.IClassCode,
                    x.StdUom,
                    x.IsActive,
                    x.StockControl))
                .ToListAsync(cancellationToken);
        }
        var masterByItem = masters.ToDictionary(x => NormalizeCode(x.ItemCode), StringComparer.OrdinalIgnoreCase);

        var asOfByBalance = await _asOfStock.GetAsync(
            db,
            company,
            branch,
            physical.Select(x => x.BalanceId).ToArray(),
            // The report includes valuation facts for the entire selected date.
            exclusiveEnd.AddTicks(-1),
            cancellationToken);

        // Keep the whole branch population when allocating its financial pool. A warehouse or
        // status filter is applied only after allocation, so it cannot inherit another pile's value.
        var physicalValues = physical
            .Select(x => new PhysicalValue(
                x,
                asOfByBalance.GetValueOrDefault(x.BalanceId)?.AsOfBaseQty ?? 0m))
            .Where(x => query.IncludeZeroQty || x.Quantity != 0m)
            .ToList();

        var itemBuckets = BuildItemBuckets(pools, physicalValues, masterByItem, query.IncludeZeroQty)
            .Where(x => MatchesItemFilter(x, query, masterByItem))
            .ToArray();
        var built = BuildRows(itemBuckets, groupBy, query);
        if (exactItem is null)
            return built;

        var exactRows = itemBuckets.Select(bucket =>
        {
            var physicalQty = Round(bucket.Physical.Sum(x => x.Quantity));
            var byWarehouse = bucket.Physical
                .GroupBy(x => NormalizeCode(x.Slice.WarehouseCode))
                .ToDictionary(
                    g => g.Key,
                    g => Round(g.Sum(x => x.Quantity)),
                    StringComparer.OrdinalIgnoreCase);
            var reportRow = built.Rows.FirstOrDefault(r =>
                string.Equals(NormalizeCode(r.ICode), NormalizeCode(bucket.ItemCode), StringComparison.OrdinalIgnoreCase)
                && string.Equals(NormalizeCode(r.StdUom), NormalizeCode(bucket.BaseUom), StringComparison.OrdinalIgnoreCase));
            return new ExactItemValuationRow(
                bucket.ItemCode,
                bucket.Description,
                bucket.BaseUom,
                Round(bucket.AuthoritativeQty),
                Round(bucket.AuthoritativeValue),
                physicalQty,
                bucket.Method,
                bucket.Methods,
                bucket.Status(physicalQty),
                bucket.Unresolved,
                bucket.HasPoolEvidence,
                byWarehouse,
                reportRow);
        }).ToArray();

        return built with
        {
            ExactItemRows = exactRows,
            SnapshotProvenance = snapshotProvenance
        };
    }

    private static async Task<StockValuationPeriodSnapshotHdr?> FindSnapshotAsync(
        AppDbContext db,
        string company,
        string branch,
        DateTime asOf,
        CancellationToken cancellationToken)
    {
        var activeEpochId = await db.StockLedgerEpochs.AsNoTracking()
            .Where(x => x.CompanyCode == company
                        && x.BranchCode == branch
                        && x.Status == StockLedgerEpochStatuses.Active)
            .Select(x => (long?)x.Id)
            .SingleOrDefaultAsync(cancellationToken);
        if (activeEpochId is null)
            return null;

        var headers = await db.StockValuationPeriodSnapshotHdrs.AsNoTracking()
            .Where(x => x.CompanyCode == company
                        && x.BranchCode == branch
                        && x.LedgerEpochId == activeEpochId.Value
                        && x.ValuationStatus == "SEALED")
            .ToListAsync(cancellationToken);

        var latest = headers
            .Select(x => (Header: x, PeriodEnd: TryPeriodEnd(x.PeriodKey)))
            .Where(x => x.PeriodEnd is not null && x.PeriodEnd.Value <= asOf)
            .GroupBy(x => x.Header.PeriodKey, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.OrderByDescending(y => y.Header.Revision).First())
            .OrderByDescending(x => x.PeriodEnd)
            .FirstOrDefault();
        if (latest.Header is null || latest.PeriodEnd is null)
            return null;

        var snapshot = await db.StockValuationPeriodSnapshotHdrs.AsNoTracking()
            .Include(x => x.Lines).SingleAsync(x => x.Id == latest.Header.Id, cancellationToken);
        var periodEnd = latest.PeriodEnd.Value;
        var periodStart = new DateTime(periodEnd.Year, periodEnd.Month, 1);
        return string.Equals(snapshot.SourceDataHash,
            StockValuationSnapshotBuilder.ComputeBoundSourceDataHash(snapshot, periodStart, periodEnd),
            StringComparison.Ordinal) ? snapshot : null;
    }

    private static IReadOnlyList<ItemBucket> BuildItemBuckets(
        IReadOnlyDictionary<PoolKey, PoolValue> pools,
        IReadOnlyList<PhysicalValue> physical,
        IReadOnlyDictionary<string, ItemMeta> masterByItem,
        bool includeZeroQty)
    {
        var itemKeys = pools.Keys.Select(x => x.ItemCode)
            .Concat(physical.Select(x => NormalizeCode(x.Slice.ItemCode)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var result = new List<ItemBucket>();

        foreach (var itemCode in itemKeys)
        {
            var itemPools = pools
                .Where(x => string.Equals(x.Key.ItemCode, itemCode, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            var itemPhysical = physical
                .Where(x => string.Equals(NormalizeCode(x.Slice.ItemCode), itemCode, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            var meta = masterByItem.GetValueOrDefault(itemCode);

            if (meta is not null && !meta.StockControl)
            {
                // Non-stock-controlled items can still have legacy balances, but they are not
                // authoritative financial inventory rows unless the caller explicitly asks for them.
                // The filter is applied here because an item with no balance has no slice to filter.
            }

            var byUom = itemPools.GroupBy(x => x.Key.BaseUom, StringComparer.OrdinalIgnoreCase).ToArray();
            if (byUom.Length == 0 && itemPhysical.Length == 0)
                continue;

            var uomGroups = byUom.Length == 0
                ? new[] { Array.Empty<KeyValuePair<PoolKey, PoolValue>>() }
                : byUom.Select(x => x.ToArray()).ToArray();
            foreach (var uomGroup in uomGroups)
            {
                var uom = uomGroup.Length == 0 ? meta?.StdUom ?? string.Empty : uomGroup[0].Key.BaseUom;
                var selectedPools = uomGroup;
                var authoritativeQty = selectedPools.Sum(x => x.Value.Qty);
                var authoritativeValue = selectedPools.Sum(x => x.Value.Value);
                var unresolved = selectedPools.Length == 0 || selectedPools.Any(x => x.Value.Unresolved);
                var matchingPhysical = itemPhysical
                    .Where(x => string.Equals(
                        NormalizeCode(x.Slice.StdUom ?? x.Slice.MasterStdUom ?? string.Empty),
                        NormalizeCode(uom),
                        StringComparison.OrdinalIgnoreCase))
                    .ToArray();

                if (selectedPools.Length == 0 && matchingPhysical.Length == 0)
                    continue;
                if (!includeZeroQty && authoritativeQty == 0m && authoritativeValue == 0m && matchingPhysical.Length == 0)
                    continue;

                result.Add(new ItemBucket(
                    itemCode,
                    meta?.Description ?? matchingPhysical.FirstOrDefault()?.Slice.Description,
                    meta?.ClassCode ?? matchingPhysical.FirstOrDefault()?.Slice.ClassCode,
                    uom,
                    authoritativeQty,
                    authoritativeValue,
                    unresolved,
                    selectedPools.Length > 0,
                    matchingPhysical,
                    selectedPools.Select(x => x.Key.CostMethod).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()));
            }
        }

        return result;
    }

    private static BuildResult BuildRows(
        IReadOnlyList<ItemBucket> buckets,
        string groupBy,
        IvStockSummaryQuery query)
    {
        var statuses = query.IStatuses.Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var search = string.IsNullOrWhiteSpace(query.SearchText) ? null : query.SearchText.Trim();
        var hasPhysicalFilter = !string.IsNullOrWhiteSpace(query.WhCode) || statuses.Count > 0 || search is not null;
        var itemRows = new List<StockValuationReportRow>();
        var allocations = new List<StockValuationReportRow>();

        foreach (var bucket in buckets)
        {
            var totalPhysicalQty = bucket.Physical.Sum(x => x.Quantity);
            itemRows.Add(new StockValuationReportRow
            {
                ICode = bucket.ItemCode,
                IDesc = bucket.Description,
                IClassCode = bucket.ClassCode,
                StdUom = bucket.HasSingleUom ? bucket.BaseUom : null,
                TotalQty = bucket.HasSingleUom ? Round(bucket.AuthoritativeQty) : 0m,
                ItemCount = 1,
                PileCount = bucket.PileCount,
                ZeroQtyPileCount = bucket.ZeroQtyPileCount,
                InventoryValue = Round(bucket.AuthoritativeValue),
                UnitCost = bucket.AuthoritativeQty == 0m ? 0m : Round(bucket.AuthoritativeValue / bucket.AuthoritativeQty),
                CostMethod = bucket.Method,
                ValuationStatus = bucket.Status(totalPhysicalQty),
                IsAllocatedWarehouseValue = false
            });

            // Allocate the branch pool to warehouses first, then each warehouse to its statuses.
            // Applying filters last keeps both the denominator and rounding stable.
            var warehouses = bucket.Physical
                .GroupBy(x => NormalizeCode(x.Slice.WarehouseCode))
                .OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (warehouses.Length == 0)
            {
                // With no physical evidence, a warehouse/status filter cannot prove this pool
                // absent. Retain it as unallocated so the caller can report it as unresolved.
                if (search is null || MatchesSearch(bucket, null, search))
                    allocations.Add(CreateAllocationRow(bucket, "(unallocated)", null, 0m, Round(bucket.AuthoritativeValue), []));
                continue;
            }
            if (Math.Abs(totalPhysicalQty) <= QuantityTolerance
                && Math.Abs(bucket.AuthoritativeValue) > QuantityTolerance)
            {
                if (!hasPhysicalFilter)
                    allocations.Add(CreateAllocationRow(bucket, "(unallocated)", null, 0m, Round(bucket.AuthoritativeValue), []));
                else
                {
                    // There is no valid denominator. Keep selected physical slices visibly
                    // unresolved instead of silently reporting an empty, apparently complete total.
                    foreach (var group in bucket.Physical.GroupBy(x =>
                                 (Warehouse: NormalizeCode(x.Slice.WarehouseCode), Status: NormalizeCode(x.Slice.ItemStatus))))
                    {
                        var slice = group.First().Slice;
                        if (MatchesPhysicalFilter(slice, bucket, query, statuses, search))
                            allocations.Add(CreateAllocationRow(bucket, slice.WarehouseCode, slice.WarehouseDescription,
                                Round(group.Sum(x => x.Quantity)), 0m, group.ToArray()));
                    }
                }
                continue;
            }

            var warehouseQty = warehouses.Select(x => x.Sum(y => y.Quantity)).ToArray();
            var warehouseResidual = Array.FindLastIndex(warehouseQty, x => Math.Abs(x) > QuantityTolerance);
            var target = Round(bucket.AuthoritativeValue);
            var assigned = 0m;
            for (var index = 0; index < warehouses.Length; index++)
            {
                var warehouse = warehouses[index];
                var warehouseValue = warehouseResidual < 0 || Math.Abs(totalPhysicalQty) <= QuantityTolerance ? 0m
                    : index == warehouseResidual ? Round(target - assigned)
                    : Round(target * warehouseQty[index] / totalPhysicalQty);
                assigned += warehouseValue;
                var groups = warehouse.GroupBy(x => NormalizeCode(x.Slice.ItemStatus))
                    .OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase).ToArray();
                var quantities = groups.Select(x => x.Sum(y => y.Quantity)).ToArray();
                var residualIndex = Array.FindLastIndex(quantities, x => Math.Abs(x) > QuantityTolerance);
                var assignedInWarehouse = 0m;
                for (var groupIndex = 0; groupIndex < groups.Length; groupIndex++)
                {
                    var group = groups[groupIndex];
                    var value = residualIndex < 0 || Math.Abs(warehouseQty[index]) <= QuantityTolerance ? 0m
                        : groupIndex == residualIndex ? Round(warehouseValue - assignedInWarehouse)
                        : Round(warehouseValue * quantities[groupIndex] / warehouseQty[index]);
                    assignedInWarehouse += value;
                    var slice = group.First().Slice;
                    if (!MatchesPhysicalFilter(slice, bucket, query, statuses, search))
                        continue;
                    allocations.Add(CreateAllocationRow(bucket, slice.WarehouseCode,
                        group.Select(x => x.Slice.WarehouseDescription).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)),
                        Round(quantities[groupIndex]), value, group.ToArray()));
                }
            }
        }

        IReadOnlyList<StockValuationReportRow> rows = groupBy switch
        {
            IvStockSummaryGroupBys.Item when !hasPhysicalFilter => itemRows,
            IvStockSummaryGroupBys.Item => GroupRows(allocations,
                x => $"{NormalizeCode(x.ICode)}\u001f{NormalizeCode(x.StdUom)}",
                (_, grouped) => MergeRows(grouped, IvStockSummaryGroupBys.Item)),
            IvStockSummaryGroupBys.ItemWarehouse => GroupRows(allocations,
                x => $"{NormalizeCode(x.ICode)}\u001f{NormalizeCode(x.StdUom)}\u001f{NormalizeCode(x.WhCode)}",
                (_, grouped) => MergeRows(grouped, IvStockSummaryGroupBys.ItemWarehouse)),
            IvStockSummaryGroupBys.Warehouse => GroupRows(allocations,
                x => x.WhCode ?? string.Empty,
                (_, grouped) => MergeRows(grouped, IvStockSummaryGroupBys.Warehouse)),
            IvStockSummaryGroupBys.Class => GroupRows(allocations,
                x => x.IClassCode ?? string.Empty,
                (_, grouped) => MergeRows(grouped, IvStockSummaryGroupBys.Class)),
            _ => itemRows
        };
        var summary = hasPhysicalFilter ? allocations : itemRows;
        return new BuildResult(rows,
            summary.Select(x => NormalizeCode(x.ICode)).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            summary.Sum(x => x.PileCount), summary.Sum(x => x.ZeroQtyPileCount),
            Round(summary.Sum(x => x.TotalQty)), Round(summary.Sum(x => x.InventoryValue)));
    }

    private static StockValuationReportRow MergeRows(
        IReadOnlyList<StockValuationReportRow> rows, string groupBy)
    {
        var first = rows[0];
        var byItem = groupBy is IvStockSummaryGroupBys.Item or IvStockSummaryGroupBys.ItemWarehouse;
        var byWarehouse = groupBy is IvStockSummaryGroupBys.Warehouse or IvStockSummaryGroupBys.ItemWarehouse;
        var qty = Round(rows.Sum(x => x.TotalQty));
        var value = Round(rows.Sum(x => x.InventoryValue));
        return new StockValuationReportRow
        {
            ICode = byItem ? first.ICode : null,
            IDesc = byItem ? first.IDesc : null,
            IClassCode = byItem || groupBy == IvStockSummaryGroupBys.Class ? first.IClassCode : null,
            IClassDesc = rows.Select(x => x.IClassDesc).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)),
            StdUom = byItem ? first.StdUom : null,
            WhCode = byWarehouse ? first.WhCode : null,
            WhDesc = byWarehouse ? rows.Select(x => x.WhDesc).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)) : null,
            TotalQty = qty,
            ItemCount = rows.Select(x => x.ICode).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            PileCount = rows.Sum(x => x.PileCount),
            ZeroQtyPileCount = rows.Sum(x => x.ZeroQtyPileCount),
            InventoryValue = value,
            UnitCost = qty == 0m ? 0m : Round(value / qty),
            CostMethod = Collapse(rows.Select(x => x.CostMethod)),
            ValuationStatus = CollapseStatus(rows.Select(x => x.ValuationStatus)),
            IsAllocatedWarehouseValue = true
        };
    }

    private static StockValuationReportRow CreateAllocationRow(
        ItemBucket bucket,
        string warehouseCode,
        string? warehouseDescription,
        decimal quantity,
        decimal value,
        IReadOnlyCollection<PhysicalValue> physical)
    {
        return new StockValuationReportRow
        {
            ICode = bucket.ItemCode,
            IDesc = bucket.Description,
            IClassCode = bucket.ClassCode,
            WhCode = warehouseCode,
            WhDesc = warehouseDescription,
            StdUom = bucket.BaseUom,
            TotalQty = quantity,
            ItemCount = 1,
            PileCount = physical.Count,
            ZeroQtyPileCount = physical.Count(x => x.Quantity == 0m),
            InventoryValue = value,
            UnitCost = quantity == 0m ? 0m : Round(value / quantity),
            CostMethod = bucket.Method,
            ValuationStatus = bucket.Status(bucket.Physical.Sum(x => x.Quantity)),
            IsAllocatedWarehouseValue = true
        };
    }

    private static IReadOnlyList<StockValuationReportRow> GroupRows(
        IReadOnlyList<StockValuationReportRow> source,
        Func<StockValuationReportRow, string> keySelector,
        Func<string, IReadOnlyList<StockValuationReportRow>, StockValuationReportRow> projector)
    {
        return source
            .GroupBy(keySelector, StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
            .Select(x => projector(x.Key, x.ToArray()))
            .ToArray();
    }

    private static IEnumerable<StockValuationReportRow> Sort(
        IReadOnlyList<StockValuationReportRow> rows,
        IvStockSummaryQuery query)
    {
        var groupBy = IvStockSummaryGroupBys.Normalize(query.GroupBy);
        IOrderedEnumerable<StockValuationReportRow> ordered = groupBy switch
        {
            IvStockSummaryGroupBys.Warehouse => rows.OrderBy(x => x.WhCode, StringComparer.OrdinalIgnoreCase),
            IvStockSummaryGroupBys.Class => rows.OrderBy(x => x.IClassCode, StringComparer.OrdinalIgnoreCase),
            IvStockSummaryGroupBys.ItemWarehouse => rows.OrderBy(x => x.ICode, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.WhCode, StringComparer.OrdinalIgnoreCase),
            _ => rows.OrderBy(x => x.ICode, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.StdUom, StringComparer.OrdinalIgnoreCase)
        };
        return query.SortDescending ? ordered.Reverse() : ordered;
    }

    private static bool MatchesItemFilter(
        ItemBucket bucket,
        IvStockSummaryQuery query,
        IReadOnlyDictionary<string, ItemMeta> masterByItem)
    {
        var item = masterByItem.GetValueOrDefault(NormalizeCode(bucket.ItemCode));
        if (!query.IncludeInactive && item?.IsActive != true)
            return false;
        if (!query.IncludeNonStockControl && item?.StockControl != true)
            return false;
        if (!string.IsNullOrWhiteSpace(query.ICode)
            && !string.Equals(bucket.ItemCode, query.ICode.Trim(), StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrWhiteSpace(query.IClassCode)
            && !string.Equals(bucket.ClassCode, query.IClassCode.Trim(), StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    private static bool MatchesPhysicalFilter(
        PhysicalSlice slice, ItemBucket bucket, IvStockSummaryQuery query,
        IReadOnlySet<string> statuses, string? search)
    {
        if (!string.IsNullOrWhiteSpace(query.WhCode)
            && !string.Equals(slice.WarehouseCode, query.WhCode.Trim(), StringComparison.OrdinalIgnoreCase))
            return false;
        if (statuses.Count > 0 && !statuses.Contains(slice.ItemStatus))
            return false;
        if (search is not null && !MatchesSearch(bucket, slice.WarehouseCode, search))
            return false;
        return true;
    }

    private static bool MatchesSearch(ItemBucket bucket, string? warehouse, string search) =>
        bucket.ItemCode.Contains(search, StringComparison.OrdinalIgnoreCase)
        || (bucket.Description?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false)
        || (warehouse?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false);

    private static void AddPool(
        IDictionary<PoolKey, PoolValue> pools,
        PoolKey key,
        decimal quantity,
        decimal value,
        bool unresolved)
    {
        if (!pools.TryGetValue(key, out var current))
        {
            current = new PoolValue();
            pools[key] = current;
        }
        current.Qty += quantity;
        current.Value += value;
        current.Unresolved |= unresolved;
    }

    private static string Collapse(IEnumerable<string> values)
    {
        var distinct = values.Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return distinct.Length == 1 ? distinct[0] : "MIXED";
    }

    private static string CollapseStatus(IEnumerable<string> values)
    {
        var statuses = values.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (statuses.Any(x => string.Equals(x, "UNRESOLVED", StringComparison.OrdinalIgnoreCase)))
            return "UNRESOLVED";
        if (statuses.Any(x => string.Equals(x, "QTY_MISMATCH", StringComparison.OrdinalIgnoreCase)))
            return "QTY_MISMATCH";
        return statuses.Length == 0 ? "UNRESOLVED" : "RESOLVED";
    }

    private static bool IsResolved(string status) =>
        string.Equals(status, "RESOLVED", StringComparison.OrdinalIgnoreCase);

    private static DateTime? TryPeriodEnd(string? periodKey)
    {
        if (!DateTime.TryParseExact(
                periodKey,
                "yyyy-MM",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var month))
            return null;
        return new DateTime(month.Year, month.Month, DateTime.DaysInMonth(month.Year, month.Month));
    }

    private static string? NormalizeMethod(string? method)
    {
        if (string.IsNullOrWhiteSpace(method))
            return null;
        var value = method.Trim().ToUpperInvariant();
        if (!StockCostMethods.All.Contains(value))
            throw new ArgumentException($"Unsupported stock costing method '{method}'.", nameof(method));
        return value;
    }

    private static string NormalizeCode(string? value) =>
        (value ?? string.Empty).Trim().ToUpperInvariant();

    private static string Required(string value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("A non-empty tenant scope is required.", name);
        return value.Trim();
    }

    private static decimal Round(decimal value) =>
        decimal.Round(value, 6, MidpointRounding.AwayFromZero);

    private readonly record struct PoolKey
    {
        public PoolKey(string itemCode, string baseUom, string costMethod)
        {
            ItemCode = NormalizeCode(itemCode);
            BaseUom = NormalizeCode(baseUom);
            CostMethod = NormalizeCode(costMethod);
        }

        public string ItemCode { get; }
        public string BaseUom { get; }
        public string CostMethod { get; }
    }

    private sealed class PoolValue
    {
        public decimal Qty { get; set; }
        public decimal Value { get; set; }
        public bool Unresolved { get; set; }
    }

    private sealed record ItemMeta(
        string ItemCode,
        string? Description,
        string? ClassCode,
        string? StdUom,
        bool IsActive,
        bool StockControl);

    private sealed record PhysicalSlice(
        int BalanceId,
        string ItemCode,
        string WarehouseCode,
        string? StdUom,
        string ItemStatus,
        string? Description,
        string? ClassCode,
        string? MasterStdUom,
        bool IsActive,
        bool StockControl,
        string? WarehouseDescription);

    private sealed record PhysicalValue(PhysicalSlice Slice, decimal Quantity);

    private sealed record FactValue(
        string ItemCode,
        string BaseUom,
        string CostMethod,
        int Direction,
        decimal BaseQty,
        decimal CostAmount,
        string ValuationStatus);

    private sealed class ItemBucket
    {
        public ItemBucket(
            string itemCode,
            string? description,
            string? classCode,
            string baseUom,
            decimal authoritativeQty,
            decimal authoritativeValue,
            bool unresolved,
            bool hasPoolEvidence,
            IReadOnlyList<PhysicalValue> physical,
            IReadOnlyList<string> methods)
        {
            ItemCode = itemCode;
            Description = description;
            ClassCode = classCode;
            BaseUom = baseUom;
            AuthoritativeQty = authoritativeQty;
            AuthoritativeValue = authoritativeValue;
            Unresolved = unresolved;
            HasPoolEvidence = hasPoolEvidence;
            Physical = physical;
            Methods = methods;
        }

        public string ItemCode { get; }
        public string? Description { get; }
        public string? ClassCode { get; }
        public string BaseUom { get; }
        public decimal AuthoritativeQty { get; }
        public decimal AuthoritativeValue { get; }
        public bool Unresolved { get; }
        public bool HasPoolEvidence { get; }
        public IReadOnlyList<PhysicalValue> Physical { get; }
        public IReadOnlyList<string> Methods { get; }
        public bool HasSingleUom => !string.IsNullOrWhiteSpace(BaseUom);
        public int PileCount => Physical.Count;
        public int ZeroQtyPileCount => Physical.Count(x => x.Quantity == 0m);
        public string Method => Methods.Count == 1 ? Methods[0] : "MIXED";

        public string Status(decimal physicalQty)
        {
            if (Unresolved
                || AuthoritativeQty < -QuantityTolerance
                || AuthoritativeValue < -QuantityTolerance
                || (Math.Abs(AuthoritativeQty) <= QuantityTolerance
                    && Math.Abs(AuthoritativeValue) > QuantityTolerance))
                return "UNRESOLVED";
            return Math.Abs(physicalQty - AuthoritativeQty) > QuantityTolerance
                ? "QTY_MISMATCH"
                : "RESOLVED";
        }
    }

    private sealed record BuildResult(
        IReadOnlyList<StockValuationReportRow> Rows,
        int ItemCount,
        int PileCount,
        int ZeroQtyPileCount,
        decimal TotalQty,
        decimal TotalValue)
    {
        public IReadOnlyList<ExactItemValuationRow> ExactItemRows { get; init; } = [];
        public ValuationSnapshotProvenance? SnapshotProvenance { get; init; }
    }
}

internal sealed record ValuationSnapshotProvenance(
    long HeaderId,
    string PeriodKey,
    int Revision,
    long Watermark,
    DateTime? PeriodEnd);

internal sealed record ExactItemValuationRow(
    string ItemCode,
    string? Description,
    string BaseUom,
    decimal AuthoritativeQty,
    decimal AuthoritativeValue,
    decimal PhysicalQty,
    string CostMethod,
    IReadOnlyList<string> Methods,
    string ValuationStatus,
    bool HasUnresolvedFact,
    bool HasPoolEvidence,
    IReadOnlyDictionary<string, decimal> PhysicalByWarehouse,
    StockValuationReportRow? ReportRow);

internal sealed record ExactItemValuationResult(
    IReadOnlyList<StockValuationReportRow> ReportRows,
    IReadOnlyList<ExactItemValuationRow> ExactRows,
    ValuationSnapshotProvenance? SnapshotProvenance);
