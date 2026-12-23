using ErpWeb.Core.Inventory;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Production;
using ErpWeb.Model.Entities.Quality;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Quality;

public sealed class QaNonGoodAuthorizationService : IQaNonGoodAuthorization
{
    public async Task<string?> ClaimDailyProductionAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        ProductionOutput output,
        CancellationToken cancellationToken = default)
    {
        var nonGood = await PrepareNonGoodAsync(db, cancellationToken);
        if (nonGood.Skip)
        {
            return null;
        }

        if (nonGood.Error is not null)
        {
            return nonGood.Error;
        }

        var policy = await QaPolicyService.LoadPublishedAsync(db, companyCode, cancellationToken);
        if (policy is null || !policy.NonGoodEnabled)
        {
            return null;
        }

        var needed = NonGoodQty(output);
        if (needed <= 0m)
        {
            return null;
        }

        var itemCode = (output.OutputItemCode ?? string.Empty).Trim();
        var uom = (output.OutputUom ?? string.Empty).Trim();
        var lotNo = (output.OutputLotNo ?? string.Empty).Trim();
        var expectedScrap = IvQty.Round(output.ScrapQty);
        var expectedReject = IvQty.Round(output.RejectQty);
        var expectedHold = IvQty.Round(output.HoldQty);

        var candidates = await db.QaNonGoodGrants
            .AsNoTracking()
            .Where(x => x.CompanyCode == companyCode
                        && x.BranchCode == branchCode
                        && x.ProductionOutputId == output.Uid
                        && x.Status == QaReceiptGrantStatuses.Open)
            .OrderBy(x => x.Uid)
            .Select(x => x.Uid)
            .ToListAsync(cancellationToken);

        var remainingNeeded = needed;
        var now = DateTime.UtcNow;
        var touchedCases = new Dictionary<long, QaCase>();
        var sawRevisionOrBucketMismatch = false;
        foreach (var grantId in candidates)
        {
            if (remainingNeeded <= 0m)
            {
                break;
            }

            var grant = await LockGrantAsync(db, grantId, cancellationToken);
            if (grant is null
                || !string.Equals(grant.Status, QaReceiptGrantStatuses.Open, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(grant.Case.Status, QaCaseStatuses.Approved, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (grant.DocumentRevision != output.DocumentRevision)
            {
                sawRevisionOrBucketMismatch = true;
                continue;
            }

            if (IvQty.Round(grant.ScrapQty) != expectedScrap
                || IvQty.Round(grant.RejectQty) != expectedReject
                || IvQty.Round(grant.HoldQty) != expectedHold)
            {
                sawRevisionOrBucketMismatch = true;
                continue;
            }

            if (!string.IsNullOrWhiteSpace(grant.ItemCode)
                && !string.Equals(grant.ItemCode.Trim(), itemCode, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(grant.Uom)
                && !string.Equals(grant.Uom.Trim(), uom, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(grant.LotNo)
                && !string.Equals(grant.LotNo.Trim(), lotNo, StringComparison.OrdinalIgnoreCase))
            {
                continue;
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
            grant.Allocations.Add(new QaNonGoodAllocation
            {
                CompanyCode = companyCode,
                BranchCode = branchCode,
                Qty = take,
                Status = QaReceiptAllocationStatuses.Posted,
                ProductionOutputId = output.Uid,
                DocumentRevision = output.DocumentRevision,
                PostedAtUtc = now
            });
            touchedCases[grant.Case.Uid] = grant.Case;
            remainingNeeded = IvQty.Round(remainingNeeded - take);
        }

        if (remainingNeeded > 0m)
        {
            if (sawRevisionOrBucketMismatch)
            {
                return $"Daily Production {output.DocumentNo} (rev {output.DocumentRevision}) scrap/reject/hold quantities or revision no longer match the approved quality inspection. Re-inspect and approve before posting.";
            }

            return $"Daily Production {output.DocumentNo} needs an approved non-good quality inspection for {needed:0.####} {uom} (short {remainingNeeded:0.####}) before it can be posted.";
        }

        foreach (var qaCase in touchedCases.Values.OrderBy(x => x.Uid))
        {
            db.QaAuditEvents.Add(new QaAuditEvent
            {
                CaseId = qaCase.Uid,
                EventType = QaAuditEvents.AllocationPosted,
                AtUtc = now,
                ByUser = "SYSTEM",
                Payload = $"Daily Production {output.DocumentNo} (rev {output.DocumentRevision}) non-good quantities posted against quality case {qaCase.CaseNo}."
            });
        }

        return null;
    }

    public Task<string?> RestoreDailyProductionAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        long productionOutputId,
        CancellationToken cancellationToken = default) =>
        RestoreDailyProductionAsync(db, companyCode, branchCode, productionOutputId, documentRevision: null, cancellationToken);

    public async Task<string?> RestoreDailyProductionAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        long productionOutputId,
        int? documentRevision,
        CancellationToken cancellationToken = default)
    {
        var nonGood = await PrepareNonGoodAsync(db, cancellationToken);
        if (nonGood.Skip)
        {
            return null;
        }

        if (nonGood.Error is not null)
        {
            return nonGood.Error;
        }

        var query = db.QaNonGoodAllocations
            .Include(x => x.Grant)
            .ThenInclude(x => x.Case)
            .Where(x => x.CompanyCode == companyCode
                        && x.BranchCode == branchCode
                        && x.ProductionOutputId == productionOutputId
                        && x.Status == QaReceiptAllocationStatuses.Posted);
        if (documentRevision is int rev)
        {
            query = query.Where(x => x.DocumentRevision == rev || x.DocumentRevision == 0);
        }

        var rows = await query
            .OrderBy(x => x.Uid)
            .ToListAsync(cancellationToken);
        if (rows.Count == 0)
        {
            return null;
        }

        var now = DateTime.UtcNow;
        var cases = new Dictionary<long, QaCase>();
        foreach (var row in rows)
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
                    ? $"Daily Production {productionOutputId} was rolled back. Approved non-good allowance is available again."
                    : $"Daily Production {productionOutputId} non-good quality allocation reversed."
            });
        }

        return null;
    }

    private static async Task<QaFeatureDecision> PrepareNonGoodAsync(
        AppDbContext db,
        CancellationToken cancellationToken)
    {
        var ready = await QaSchemaReadiness.EvaluateAsync(db, cancellationToken);
        return ready.ForFeature(ready.NonGood);
    }

    private static async Task<QaNonGoodGrant?> LockGrantAsync(
        AppDbContext db,
        long id,
        CancellationToken cancellationToken)
    {
        QaNonGoodGrant? grant;
        if (db.Database.IsSqlServer())
        {
            grant = await db.QaNonGoodGrants
                .FromSqlInterpolated($"SELECT * FROM dbo.QaNonGoodGrant WITH (UPDLOCK, HOLDLOCK) WHERE UID={id}")
                .AsTracking()
                .SingleOrDefaultAsync(cancellationToken);
        }
        else
        {
            grant = await db.QaNonGoodGrants.SingleOrDefaultAsync(x => x.Uid == id, cancellationToken);
        }

        if (grant is not null)
        {
            await db.Entry(grant).Reference(x => x.Case).LoadAsync(cancellationToken);
            await db.Entry(grant).Collection(x => x.Allocations).LoadAsync(cancellationToken);
        }

        return grant;
    }

    internal static decimal NonGoodQty(ProductionOutput output) =>
        IvQty.Round(output.ScrapQty + output.RejectQty + output.HoldQty);
}
