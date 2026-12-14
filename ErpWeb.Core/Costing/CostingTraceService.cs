using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.StockLedger;
using ErpWeb.Core.StockLedger.Costing;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.StockLedger;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Costing;

public sealed class CostingTraceService : ICostingTraceService
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IInventoryTenantContext _tenant;
    private readonly IAccessRightService _access;

    public CostingTraceService(
        IDbContextFactory<AppDbContext> dbFactory,
        IInventoryTenantContext tenant,
        IAccessRightService access)
    {
        _dbFactory = dbFactory;
        _tenant = tenant;
        _access = access;
    }

    public async Task<CostingTracePage> GetItemTimelineAsync(
        CostingTraceQuery query,
        CancellationToken cancellationToken = default)
    {
        if (!await _access.CanAsync(MenuCodes.InventoryCostingCenter, PermissionCodes.Access, cancellationToken))
            return new CostingTracePage { Denied = true, Error = "Not authorized." };
        var scope = _tenant.TryBranchScope();
        if (scope?.BranchCode is null)
            return new CostingTracePage { Error = "A trusted company and branch are required." };
        if (string.IsNullOrWhiteSpace(query.ItemCode))
            return new CostingTracePage { Error = "Item is required." };

        var showMoney = await _access.CanAsync(MenuCodes.InventoryCostingCenter, PermissionCodes.ViewCost, cancellationToken);
        var item = query.ItemCode.Trim();
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var coverage = await DescribeEpochAsync(db, scope.CompanyCode, scope.BranchCode, cancellationToken);
        if (coverage != CostingEpochCoverage.V2)
        {
            return new CostingTracePage
            {
                MonetaryValuesVisible = showMoney,
                EpochCoverage = coverage,
                Error = coverage == CostingEpochCoverage.NoActiveEpoch
                    ? "No active ledger epoch. The item trace is not authoritative."
                    : "Ledger epoch coverage is unresolved. The item trace stays blocked until it is reconciled."
            };
        }
        var facts = await db.StockValuationFacts.AsNoTracking()
            .Where(x => x.CompanyCode == scope.CompanyCode
                && x.BranchCode == scope.BranchCode
                && x.ItemCode == item
                && x.StockPosting!.SealedAtUtc != null)
            .OrderBy(x => x.EffectiveAt)
            .ThenBy(x => x.StockPosting!.PostingSequence)
            .ThenBy(x => x.PostingLineNo)
            .ThenBy(x => x.SplitOrdinal)
            .Select(x => new FactRow(
                x.StockPostingId,
                x.StockPosting!.PostingSequence,
                x.PostingLineNo,
                x.SplitOrdinal,
                x.EffectiveAt,
                x.SourceDocumentType,
                x.SourceDocumentNo,
                x.MovementCode,
                x.WarehouseCode,
                x.Direction,
                x.BaseQty,
                x.CostAmount,
                x.UnitCost,
                x.ValuationSource,
                x.ValuationStatus,
                x.ReversesValuationFactId != null))
            .ToListAsync(cancellationToken);

        // Date-only picker values arrive at midnight; include the full selected date while
        // preserving exact upper bounds when a caller supplies a non-zero time of day.
        DateTime? toExclusive = query.To is DateTime toDate && toDate.TimeOfDay == TimeSpan.Zero
            ? toDate.Date.AddDays(1)
            : null;

        decimal qty = 0m;
        decimal value = 0m;
        var anchorQty = 0m;
        var anchorValue = 0m;
        var lines = new List<CostingTraceLine>();
        foreach (var fact in facts)
        {
            var beforeWindow = query.From is not null && fact.EffectiveAt < query.From.Value;
            if (!beforeWindow)
            {
                if (toExclusive is DateTime exclusiveEnd && fact.EffectiveAt >= exclusiveEnd)
                    break;
                if (toExclusive is null && query.To is DateTime exactTo && fact.EffectiveAt > exactTo)
                    break;
            }
            qty = StockLedgerPrecision.Quantity(qty + (fact.Direction * fact.BaseQty));
            value = StockLedgerPrecision.Money(value + (fact.Direction * fact.CostAmount));
            if (beforeWindow)
            {
                anchorQty = qty;
                anchorValue = value;
                continue;
            }

            var average = qty == 0m ? 0m : StockLedgerPrecision.Money(value / qty);
            var displayed = string.IsNullOrWhiteSpace(query.WarehouseCode)
                || string.Equals(fact.WarehouseCode, query.WarehouseCode.Trim(), StringComparison.OrdinalIgnoreCase);
            if (!displayed)
                continue;

            lines.Add(new CostingTraceLine(
                fact.StockPostingId,
                fact.PostingSequence,
                fact.PostingLineNo,
                fact.SplitOrdinal,
                fact.EffectiveAt,
                fact.SourceDocumentType,
                fact.SourceDocumentNo,
                fact.MovementCode,
                fact.WarehouseCode,
                fact.Direction > 0 ? fact.BaseQty : 0m,
                fact.Direction < 0 ? fact.BaseQty : 0m,
                qty,
                showMoney && fact.Direction > 0 ? fact.CostAmount : null,
                showMoney && fact.Direction < 0 ? fact.CostAmount : null,
                showMoney ? value : null,
                showMoney ? fact.UnitCost : null,
                showMoney ? average : null,
                fact.ValuationSource,
                fact.ValuationStatus,
                fact.IsReversal));
        }

        var anchorAverage = anchorQty == 0m ? 0m : StockLedgerPrecision.Money(anchorValue / anchorQty);
        return new CostingTracePage
        {
            MonetaryValuesVisible = showMoney,
            EpochCoverage = coverage,
            Anchor = new CostingTraceAnchor(
                anchorQty,
                showMoney ? anchorValue : 0m,
                showMoney ? anchorAverage : 0m),
            Lines = lines
        };
    }

    public async Task<CostingBackdateImpactPage> GetBackdateImpactAsync(
        string itemCode,
        DateTime asOf,
        CancellationToken cancellationToken = default)
    {
        if (!await _access.CanAsync(MenuCodes.InventoryCostingCenter, PermissionCodes.Access, cancellationToken))
            return new CostingBackdateImpactPage { Denied = true, Error = "Not authorized." };
        var scope = _tenant.TryBranchScope();
        if (scope?.BranchCode is null)
            return new CostingBackdateImpactPage { Error = "A trusted company and branch are required." };
        if (string.IsNullOrWhiteSpace(itemCode))
            return new CostingBackdateImpactPage { Error = "Item is required." };

        var item = itemCode.Trim();
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var coverage = await DescribeEpochAsync(db, scope.CompanyCode, scope.BranchCode, cancellationToken);
        if (coverage != CostingEpochCoverage.V2)
        {
            return new CostingBackdateImpactPage
            {
                ItemCode = item,
                AsOf = asOf,
                Error = coverage == CostingEpochCoverage.NoActiveEpoch
                    ? "No active ledger epoch."
                    : "Epoch coverage is unresolved; backdate impact stays blocked."
            };
        }

        var baseQuery = db.StockPostings.AsNoTracking()
            .Where(p => p.CompanyCode == scope.CompanyCode
                && p.BranchCode == scope.BranchCode
                && p.SealedAtUtc != null
                && p.PostingRole == "PRIMARY"
                && db.StockValuationFacts.Any(f =>
                    f.StockPostingId == p.Id
                    && f.CompanyCode == scope.CompanyCode
                    && f.BranchCode == scope.BranchCode
                    && f.ItemCode == item
                    && f.EffectiveAt > asOf))
            .Select(p => new
            {
                p.Id,
                p.EffectiveAt,
                p.SourceDocumentType,
                p.SourceDocumentNo,
                p.PostingRole
            });

        // Always find open (unreversed) later PRIMARY postings first so already-reversed
        // postings cannot crowd out an open blocker beyond the 50-row display limit.
        var openRows = await baseQuery
            .Where(x => !db.StockPostings.Any(r =>
                r.CompanyCode == scope.CompanyCode
                && r.BranchCode == scope.BranchCode
                && r.ReversesPostingId == x.Id
                && r.SealedAtUtc != null))
            .OrderByDescending(x => x.EffectiveAt)
            .ThenByDescending(x => x.Id)
            .Take(51)
            .ToListAsync(cancellationToken);
        var hasMoreOpen = openRows.Count > 50;
        if (hasMoreOpen)
            openRows.RemoveAt(50);

        var remaining = 50 - openRows.Count;
        var reversedRows = remaining <= 0
            ? []
            : await baseQuery
                .Where(x => db.StockPostings.Any(r =>
                    r.CompanyCode == scope.CompanyCode
                    && r.BranchCode == scope.BranchCode
                    && r.ReversesPostingId == x.Id
                    && r.SealedAtUtc != null))
                .OrderByDescending(x => x.EffectiveAt)
                .ThenByDescending(x => x.Id)
                .Take(remaining)
                .ToListAsync(cancellationToken);

        var blockers = openRows.Select(x => (Row: x, AlreadyReversed: false))
            .Concat(reversedRows.Select(x => (Row: x, AlreadyReversed: true)))
            .OrderByDescending(x => x.Row.EffectiveAt)
            .ThenByDescending(x => x.Row.Id)
            .Select(x => new CostingBackdateBlocker(
                x.Row.Id,
                x.Row.EffectiveAt,
                x.Row.SourceDocumentType,
                x.Row.SourceDocumentNo,
                InventoryValuationService.FormatBlockingDocumentLabel(
                    x.Row.SourceDocumentType, x.Row.SourceDocumentNo, null),
                x.Row.PostingRole,
                x.AlreadyReversed))
            .ToArray();

        var actionable = openRows.Count;
        var asOfText = asOf.ToString("yyyy-MM-dd HH:mm");
        var guidance = actionable == 0
            ? $"No open later PRIMARY cost postings for {item} after {asOfText}. You can post a document dated on/before this time for this item."
            : hasMoreOpen
                ? $"To post {item} on/before {asOfText}, roll back at least {actionable}+ later document(s) newest-first (showing newest {actionable}; Preview rollback on each), then post, then re-post them in date order."
                : $"To post {item} on/before {asOfText}, roll back these {actionable} later document(s) newest-first (Preview rollback on each), then post, then re-post them in date order.";

        return new CostingBackdateImpactPage
        {
            ItemCode = item,
            AsOf = asOf,
            Guidance = guidance,
            Blockers = blockers
        };
    }

    private static async Task<string> DescribeEpochAsync(
        AppDbContext db, string company, string branch, CancellationToken cancellationToken)
    {
        var epochs = await db.StockLedgerEpochs.AsNoTracking()
            .Where(x => x.CompanyCode == company && x.BranchCode == branch)
            .Select(x => new { x.Id, x.Status })
            .ToListAsync(cancellationToken);
        var active = epochs.Where(x => string.Equals(x.Status, StockLedgerEpochStatuses.Active, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (active.Length == 0)
            return CostingEpochCoverage.NoActiveEpoch;

        return await StockValuationEpochGuard.HasUnresolvedCrossEpochAsync(db, company, branch, cancellationToken)
            ? CostingEpochCoverage.UnresolvedCrossEpoch
            : CostingEpochCoverage.V2;
    }

    private sealed record FactRow(
        long StockPostingId,
        long PostingSequence,
        int PostingLineNo,
        int SplitOrdinal,
        DateTime EffectiveAt,
        string SourceDocumentType,
        string SourceDocumentNo,
        string MovementCode,
        string? WarehouseCode,
        int Direction,
        decimal BaseQty,
        decimal CostAmount,
        decimal UnitCost,
        string ValuationSource,
        string ValuationStatus,
        bool IsReversal);
}
