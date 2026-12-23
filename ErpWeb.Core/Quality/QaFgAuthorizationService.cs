using ErpWeb.Core.Inventory;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Production;
using ErpWeb.Model.Entities.Quality;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Quality;

public sealed class QaFgAuthorizationService : IQaFgAuthorization
{
    public const string FgStagingStage = "FG_STAGING";

    public async Task<string?> ClaimFinishedGoodAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        ProductionFinishedGoodReceipt receipt,
        IReadOnlyDictionary<long, ProductionBalLot> pools,
        CancellationToken cancellationToken = default)
    {
        var fg = await PrepareFgAsync(db, cancellationToken);
        if (fg.Skip)
        {
            return null;
        }

        if (fg.Error is not null)
        {
            return fg.Error;
        }

        var policy = await QaPolicyService.LoadPublishedAsync(db, companyCode, cancellationToken);
        if (policy is null || !policy.FinalFgInspectionEnabled)
        {
            return null;
        }

        var activeSources = receipt.DocumentRevision > 0
            ? receipt.Sources.Where(x => x.DocumentRevision == receipt.DocumentRevision).ToList()
            : receipt.Sources.ToList();
        if (activeSources.Count == 0)
        {
            return null;
        }

        var needs = new List<FgNeed>();
        foreach (var source in activeSources
            .OrderBy(x => x.ProductionBalLotId)
            .ThenBy(x => x.Id))
        {
            if (!pools.TryGetValue(source.ProductionBalLotId, out var pool))
            {
                return $"Source staging lot {source.ProductionBalLotId} was not found for quality validation.";
            }

            var qty = IvQty.Round(source.BaseQty);
            if (qty <= 0m)
            {
                return $"Source staging lot {source.ProductionBalLotId} has a non-positive base quantity.";
            }

            needs.Add(new FgNeed(source, pool, qty));
        }

        var lockedGrants = new Dictionary<long, QaFgGrant>();
        var touchedCases = new Dictionary<long, QaCase>();
        var now = DateTime.UtcNow;
        foreach (var need in needs)
        {
            var error = await ClaimLineAsync(
                db,
                companyCode,
                branchCode,
                receipt,
                need,
                lockedGrants,
                touchedCases,
                now,
                cancellationToken);
            if (error is not null)
            {
                return error;
            }
        }

        foreach (var qaCase in touchedCases.Values.OrderBy(x => x.Uid))
        {
            db.QaAuditEvents.Add(new QaAuditEvent
            {
                CaseId = qaCase.Uid,
                EventType = QaAuditEvents.AllocationPosted,
                AtUtc = now,
                ByUser = "SYSTEM",
                Payload = $"Finished-good receipt {receipt.BatchId} (rev {receipt.DocumentRevision}) posted against quality case {qaCase.CaseNo}."
            });
        }

        return null;
    }

    public Task<string?> RestoreFinishedGoodAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        int batchId,
        CancellationToken cancellationToken = default) =>
        RestoreFinishedGoodAsync(db, companyCode, branchCode, batchId, documentRevision: null, cancellationToken);

    public async Task<string?> RestoreFinishedGoodAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        int batchId,
        int? documentRevision,
        CancellationToken cancellationToken = default)
    {
        var fg = await PrepareFgAsync(db, cancellationToken);
        if (fg.Skip)
        {
            return null;
        }

        if (fg.Error is not null)
        {
            return fg.Error;
        }

        var query = db.QaFgAllocations
            .Include(x => x.Grant)
            .ThenInclude(x => x.Case)
            .Where(x => x.CompanyCode == companyCode
                        && x.BranchCode == branchCode
                        && x.BatchId == batchId
                        && x.Status == QaReceiptAllocationStatuses.Posted);
        if (documentRevision is int rev)
        {
            query = query.Where(x => x.DocumentRevision == rev || x.DocumentRevision == 0);
        }

        var posted = await query
            .OrderBy(x => x.Uid)
            .ToListAsync(cancellationToken);
        if (posted.Count == 0)
        {
            return null;
        }

        var now = DateTime.UtcNow;
        var cases = new Dictionary<long, QaCase>();
        foreach (var row in posted)
        {
            row.Status = QaReceiptAllocationStatuses.Reversed;
            row.ReversedAtUtc = now;
            cases[row.Grant.Case.Uid] = row.Grant.Case;
        }

        foreach (var qaCase in cases.Values.OrderBy(x => x.Uid))
        {
            var reopened = string.Equals(qaCase.Status, QaCaseStatuses.Closed, StringComparison.OrdinalIgnoreCase);
            if (reopened)
            {
                qaCase.Status = QaCaseStatuses.Approved;
                qaCase.ModifiedDate = now;
                qaCase.ModifiedBy = "SYSTEM";
            }

            db.QaAuditEvents.Add(new QaAuditEvent
            {
                CaseId = qaCase.Uid,
                EventType = reopened ? QaAuditEvents.ReopenedForReissue : QaAuditEvents.AllocationReversed,
                AtUtc = now,
                ByUser = "SYSTEM",
                Payload = reopened
                    ? $"Finished-good receipt {batchId} was rolled back. Accepted quantity is available again."
                    : $"Finished-good receipt {batchId} quality allocation reversed."
            });
        }

        return null;
    }

    public async Task<string?> AssertWipAdjustmentAllowedAsync(
        AppDbContext db,
        string companyCode,
        IEnumerable<ProductionBalLot> pools,
        CancellationToken cancellationToken = default)
    {
        var fg = await PrepareFgAsync(db, cancellationToken);
        if (fg.Skip)
        {
            return null;
        }

        if (fg.Error is not null)
        {
            return fg.Error;
        }

        var policy = await QaPolicyService.LoadPublishedAsync(db, companyCode, cancellationToken);
        if (policy is null || !policy.FinalFgInspectionEnabled)
        {
            return null;
        }

        var blocked = pools
            .Where(x => string.Equals(x.BalanceStage, FgStagingStage, StringComparison.OrdinalIgnoreCase))
            .OrderBy(x => x.Uid)
            .FirstOrDefault();
        if (blocked is null)
        {
            return null;
        }

        return $"WIP adjustments on FG staging lot {blocked.Uid} ({blocked.ItemCode}) are blocked while finished-goods quality inspection is enabled.";
    }

    private static async Task<QaFeatureDecision> PrepareFgAsync(
        AppDbContext db,
        CancellationToken cancellationToken)
    {
        var ready = await QaSchemaReadiness.EvaluateAsync(db, cancellationToken);
        return ready.ForFeature(ready.FinalFg);
    }

    private static async Task<string?> ClaimLineAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        ProductionFinishedGoodReceipt receipt,
        FgNeed need,
        Dictionary<long, QaFgGrant> lockedGrants,
        Dictionary<long, QaCase> touchedCases,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var itemCode = (need.Pool.ItemCode ?? string.Empty).Trim();
        var uom = (!string.IsNullOrWhiteSpace(need.Source.BaseUom) ? need.Source.BaseUom : need.Pool.BaseUom ?? string.Empty).Trim();
        var poolPhysicalLot = (need.Pool.PhysicalLotNo ?? string.Empty).Trim();
        var poolLot = (need.Pool.LotNo ?? string.Empty).Trim();
        var candidates = await db.QaFgGrants
            .AsNoTracking()
            .Where(x => x.CompanyCode == companyCode
                        && x.BranchCode == branchCode
                        && x.Status == QaReceiptGrantStatuses.Open
                        && x.ProductionBalLotId == need.Source.ProductionBalLotId
                        && x.ItemCode == itemCode
                        && x.Uom == uom)
            .OrderBy(x => x.Uid)
            .Select(x => x.Uid)
            .ToListAsync(cancellationToken);

        var remainingNeeded = need.Qty;
        foreach (var grantId in candidates)
        {
            if (remainingNeeded <= 0m)
            {
                break;
            }

            var grant = await LockGrantAsync(db, grantId, lockedGrants, cancellationToken);
            if (grant is null
                || !string.Equals(grant.Status, QaReceiptGrantStatuses.Open, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(grant.Case.Status, QaCaseStatuses.Approved, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(grant.LotNo))
            {
                var grantLot = grant.LotNo.Trim();
                var matchesLot = (poolPhysicalLot.Length > 0 && string.Equals(grantLot, poolPhysicalLot, StringComparison.OrdinalIgnoreCase))
                    || (poolLot.Length > 0 && string.Equals(grantLot, poolLot, StringComparison.OrdinalIgnoreCase));
                if (!matchesLot)
                {
                    continue;
                }
            }

            var posted = IvQty.Round(grant.Allocations
                .Where(x => x.Status == QaReceiptAllocationStatuses.Posted)
                .Sum(x => x.Qty));
            var remaining = IvQty.Round(grant.AcceptedQty - posted);
            if (remaining <= 0m)
            {
                continue;
            }

            var take = remaining >= remainingNeeded ? remainingNeeded : remaining;
            grant.Allocations.Add(new QaFgAllocation
            {
                CompanyCode = companyCode,
                BranchCode = branchCode,
                Qty = take,
                Status = QaReceiptAllocationStatuses.Posted,
                BatchId = receipt.BatchId,
                SourceId = need.Source.Id,
                DocumentRevision = need.Source.DocumentRevision,
                PostedAtUtc = now
            });
            touchedCases[grant.Case.Uid] = grant.Case;
            remainingNeeded = IvQty.Round(remainingNeeded - take);
        }

        if (remainingNeeded > 0m)
        {
            return FriendlyShortage(need.Pool.WorkOrderNo, need.Source.ProductionBalLotId, need.Qty, remainingNeeded);
        }

        return null;
    }

    private static async Task<QaFgGrant?> LockGrantAsync(
        AppDbContext db,
        long id,
        Dictionary<long, QaFgGrant> lockedGrants,
        CancellationToken cancellationToken)
    {
        if (lockedGrants.TryGetValue(id, out var cached))
        {
            return cached;
        }

        QaFgGrant? grant;
        if (db.Database.IsSqlServer())
        {
            grant = await db.QaFgGrants
                .FromSqlInterpolated($"SELECT * FROM dbo.QaFgGrant WITH (UPDLOCK, HOLDLOCK) WHERE UID = {id}")
                .AsTracking()
                .SingleOrDefaultAsync(cancellationToken);
        }
        else
        {
            grant = await db.QaFgGrants.FirstOrDefaultAsync(x => x.Uid == id, cancellationToken);
        }

        if (grant is not null)
        {
            await db.Entry(grant).Reference(x => x.Case).LoadAsync(cancellationToken);
            await db.Entry(grant).Collection(x => x.Allocations).LoadAsync(cancellationToken);
            lockedGrants[id] = grant;
        }

        return grant;
    }

    private static string FriendlyShortage(string? workOrderNo, long poolId, decimal requested, decimal shortfall) =>
        $"This finished-good receipt needs an approved quality inspection before it can be posted. "
        + $"Work order {workOrderNo ?? "—"} lot {poolId} is short {shortfall:0.####} of the {requested:0.####} requested. "
        + "Inspect and approve the staging lot, then post only the accepted quantity.";

    private readonly record struct FgNeed(ProductionFinishedGoodSource Source, ProductionBalLot Pool, decimal Qty);
}
