using ErpWeb.Core.Inventory;
using ErpWeb.Core.Purchase;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Quality;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Quality;

public sealed class QaReceiptAuthorizationService : IQaReceiptAuthorization
{
    public async Task<string?> ClaimGoodsReceiptAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        string trxType,
        IvTrxBatch batch,
        IReadOnlyList<IvTrxBatchDetail> details,
        CancellationToken cancellationToken = default)
    {
        if (string.Equals(trxType, IvTrxTypes.NonStockGoodsReceive, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var incoming = await PrepareIncomingAsync(db, cancellationToken);
        if (incoming.Skip)
        {
            return null;
        }

        if (incoming.Error is not null)
        {
            return incoming.Error;
        }

        var policy = await QaPolicyService.LoadPublishedAsync(db, companyCode, cancellationToken);
        if (policy is null || !policy.IncomingInspectionEnabled)
        {
            return null;
        }

        if (details is null || details.Count == 0)
        {
            return null;
        }

        var itemCodes = details
            .Select(x => (x.ICode ?? string.Empty).Trim())
            .Where(x => x.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var stockMasters = itemCodes.Count == 0
            ? new Dictionary<string, (bool StockControl, string? StdUom)>(StringComparer.OrdinalIgnoreCase)
            : (await db.IvStockMasters.AsNoTracking()
                .Where(x => x.CompanyCode == companyCode && itemCodes.Contains(x.ICode))
                .Select(x => new { x.ICode, x.StockControl, x.StdUom })
                .ToListAsync(cancellationToken))
                .ToDictionary(x => x.ICode, x => (x.StockControl, x.StdUom), StringComparer.OrdinalIgnoreCase);

        var needs = new List<ReceiptNeed>();
        foreach (var detail in details)
        {
            var code = (detail.ICode ?? string.Empty).Trim();
            var hasMaster = stockMasters.TryGetValue(code, out var master);
            // Fail closed if stock master is missing; only explicit StockControl == false is non-stock exempt.
            var stockControlled = !hasMaster || master.StockControl;
            if (!stockControlled)
            {
                continue;
            }

            var stdUom = !string.IsNullOrWhiteSpace(detail.ToStdUom)
                ? detail.ToStdUom.Trim()
                : (master.StdUom ?? string.Empty).Trim();
            var purUom = !string.IsNullOrWhiteSpace(detail.ToPurUom)
                ? detail.ToPurUom.Trim()
                : stdUom;
            var stdQty = IvQty.Round(detail.ToStdQty ?? 0m);
            var purQty = PoOrderCalc.RoundQty(detail.ToPurQty ?? detail.ToStdQty ?? 0m);
            needs.Add(new ReceiptNeed(detail, stdQty, purQty, stdUom, purUom));
        }

        if (needs.Count == 0)
        {
            return null;
        }

        var link = await db.QaReceiptBatchLinks.AsNoTracking()
            .SingleOrDefaultAsync(
                x => x.CompanyCode == companyCode
                     && x.BranchCode == branchCode
                     && x.BatchNo == batch.BatchNo,
                cancellationToken);
        if (link is null)
        {
            return "This goods receipt must be linked to an approved incoming quality inspection delivery before it can be posted.";
        }

        var qaCase = await db.QaCases
            .SingleOrDefaultAsync(
                x => x.CompanyCode == companyCode
                     && x.BranchCode == branchCode
                     && x.Uid == link.CaseId
                     && x.DeliveryInstanceId == link.DeliveryInstanceId,
                cancellationToken);
        if (qaCase is null
            || !string.Equals(qaCase.SourceType, QaSourceTypes.IncomingPreGrn, StringComparison.OrdinalIgnoreCase))
        {
            return "The linked incoming quality inspection delivery was not found.";
        }

        if (!string.Equals(qaCase.Status, QaCaseStatuses.Approved, StringComparison.OrdinalIgnoreCase))
        {
            return $"Quality case {qaCase.CaseNo} is {qaCase.Status} and cannot authorize goods receipt posting.";
        }

        var supplierError = await ValidateSupplierBindingAsync(
            db, companyCode, branchCode, qaCase, needs, cancellationToken);
        if (supplierError is not null)
        {
            return supplierError;
        }

        var orderedNeeds = needs
            .OrderBy(x => (x.Detail.PoNo ?? string.Empty).Trim(), StringComparer.Ordinal)
            .ThenBy(x => x.Detail.PoRelNo ?? (short)0)
            .ThenBy(x => x.Detail.PoLineNo ?? (short)0)
            .ThenBy(x => (x.Detail.ICode ?? string.Empty).Trim(), StringComparer.Ordinal)
            .ThenBy(x => (x.Detail.ToLotNo ?? string.Empty).Trim(), StringComparer.Ordinal)
            .ThenBy(x => x.Detail.TrxLineNo)
            .ToList();

        var lockedGrants = new Dictionary<long, QaReceiptGrant>();
        var now = DateTime.UtcNow;
        foreach (var need in orderedNeeds)
        {
            var error = await ClaimLineAsync(
                db,
                companyCode,
                branchCode,
                qaCase,
                link.DeliveryInstanceId,
                need,
                lockedGrants,
                now,
                cancellationToken);
            if (error is not null)
            {
                return error;
            }
        }

        var rev = orderedNeeds.Select(x => x.Detail.DocumentRevision).Distinct().FirstOrDefault();
        db.QaAuditEvents.Add(new QaAuditEvent
        {
            CaseId = qaCase.Uid,
            EventType = QaAuditEvents.AllocationPosted,
            AtUtc = now,
            ByUser = "SYSTEM",
            Payload = $"Goods receipt {batch.BatchNo} (rev {rev}) posted against delivery {qaCase.CaseNo}."
        });

        return null;
    }

    public async Task<string?> RestoreGoodsReceiptAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        int batchNo,
        IReadOnlyList<IvTrxBatchDetail> details,
        CancellationToken cancellationToken = default)
    {
        var incoming = await PrepareIncomingAsync(db, cancellationToken);
        if (incoming.Skip)
        {
            return null;
        }

        if (incoming.Error is not null)
        {
            return incoming.Error;
        }

        int? targetRevision = null;
        if (details is { Count: > 0 })
        {
            var revisions = details.Select(x => x.DocumentRevision).Distinct().ToArray();
            if (revisions.Length > 1)
            {
                return "Goods receipt lines have inconsistent posting revisions.";
            }

            targetRevision = revisions[0];
        }

        var query = db.QaReceiptAllocations
            .Include(x => x.Grant)
            .ThenInclude(x => x.Case)
            .Where(x => x.CompanyCode == companyCode
                        && x.BranchCode == branchCode
                        && x.BatchNo == batchNo
                        && x.Status == QaReceiptAllocationStatuses.Posted);
        if (targetRevision.HasValue)
        {
            var rev = targetRevision.Value;
            query = query.Where(x => x.DocumentRevision == rev);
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
                    ? $"Goods receipt {batchNo} was rolled back. Accepted quantity is available again."
                    : $"Goods receipt {batchNo} quality allocation reversed."
            });
        }

        return null;
    }

    private static async Task<string?> ValidateSupplierBindingAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        QaCase qaCase,
        IReadOnlyList<ReceiptNeed> needs,
        CancellationToken cancellationToken)
    {
        var poKeys = needs
            .Select(x => (
                PoNo: (x.Detail.PoNo ?? string.Empty).Trim(),
                PoRelNo: x.Detail.PoRelNo ?? (short)0))
            .Distinct()
            .ToList();
        var poNos = poKeys.Select(x => x.PoNo).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var headers = await db.PoOrders.AsNoTracking()
            .Where(x => x.CompanyCode == companyCode
                        && x.BranchCode == branchCode
                        && poNos.Contains(x.PoNo))
            .Select(x => new { x.PoNo, x.PoRelNo, x.VendCode, x.PoType })
            .ToListAsync(cancellationToken);

        string? receiptSupplier = null;
        foreach (var key in poKeys)
        {
            var header = headers.FirstOrDefault(x =>
                string.Equals(x.PoNo, key.PoNo, StringComparison.OrdinalIgnoreCase)
                && x.PoRelNo == key.PoRelNo);
            if (header is null)
            {
                return $"PO {key.PoNo}/{key.PoRelNo} was not found for quality validation.";
            }

            if (PoOrderPurpose.IsSubcon(header.PoType)) return PoOrderPurpose.GoodsReceiptDenied;
            var vend = (header.VendCode ?? string.Empty).Trim();
            if (receiptSupplier is null)
            {
                receiptSupplier = vend;
            }
            else if (!string.Equals(receiptSupplier, vend, StringComparison.OrdinalIgnoreCase))
            {
                return "A quality-linked goods receipt cannot combine purchase orders from different suppliers.";
            }

            if (!string.IsNullOrWhiteSpace(qaCase.SupplierCode)
                && !string.Equals(qaCase.SupplierCode.Trim(), vend, StringComparison.OrdinalIgnoreCase))
            {
                return $"PO {key.PoNo} supplier does not match quality case {qaCase.CaseNo}.";
            }
        }

        return null;
    }

    private static async Task<QaFeatureDecision> PrepareIncomingAsync(
        AppDbContext db,
        CancellationToken cancellationToken)
    {
        var ready = await QaSchemaReadiness.EvaluateAsync(db, cancellationToken);
        return ready.ForFeature(ready.Incoming);
    }

    private static async Task<string?> ClaimLineAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        QaCase qaCase,
        Guid deliveryInstanceId,
        ReceiptNeed need,
        Dictionary<long, QaReceiptGrant> lockedGrants,
        DateTime now,
        CancellationToken cancellationToken)
    {
        if (need.StdQty <= 0m || need.PurQty <= 0m)
        {
            return $"PO {need.Detail.PoNo} line {need.Detail.PoLineNo} has a non-positive receive quantity.";
        }

        var poNo = (need.Detail.PoNo ?? string.Empty).Trim();
        var itemCode = (need.Detail.ICode ?? string.Empty).Trim();
        var lotNo = (need.Detail.ToLotNo ?? string.Empty).Trim();

        var candidates = await db.QaReceiptGrants
            .AsNoTracking()
            .Where(x => x.CompanyCode == companyCode
                        && x.BranchCode == branchCode
                        && x.CaseId == qaCase.Uid
                        && x.DeliveryInstanceId == deliveryInstanceId
                        && x.Status == QaReceiptGrantStatuses.Open
                        && x.PoNo == poNo
                        && x.PoRelNo == need.Detail.PoRelNo
                        && x.PoLineNo == need.Detail.PoLineNo
                        && x.ItemCode == itemCode
                        && x.Uom == need.StdUom)
            .OrderBy(x => x.Uid)
            .Select(x => x.Uid)
            .ToListAsync(cancellationToken);

        if (candidates.Count == 0)
        {
            return $"Quality case {qaCase.CaseNo} has no approved incoming quality grant for PO {poNo} line {need.Detail.PoLineNo} ({itemCode}, base UOM {need.StdUom}).";
        }

        var matchedAny = false;
        foreach (var grantId in candidates)
        {
            var grant = await LockGrantAsync(db, grantId, lockedGrants, cancellationToken);
            if (grant is null || !string.Equals(grant.Status, QaReceiptGrantStatuses.Open, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(grant.LotNo)
                && !string.Equals(grant.LotNo.Trim(), lotNo, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            matchedAny = true;

            if (grant.SourceAcceptedQty is decimal maxSource
                && grant.ConversionFactor is decimal factor
                && factor > 0m)
            {
                if (!string.IsNullOrWhiteSpace(grant.SourceUom)
                    && !string.Equals(grant.SourceUom.Trim(), need.PurUom, StringComparison.OrdinalIgnoreCase))
                {
                    return $"PO {poNo} line {need.Detail.PoLineNo} UOM '{need.PurUom}' does not match quality case {qaCase.CaseNo} UOM '{grant.SourceUom}'.";
                }

                var expectedStd = PoOrderCalc.ComputeStdQty(need.PurQty, factor);
                if (need.StdQty != expectedStd)
                {
                    return $"PO {poNo} line {need.Detail.PoLineNo} base quantity ({need.StdQty:0.####} {need.StdUom}) does not match the approved quality conversion factor ({factor:0.######}).";
                }

                var active = grant.Allocations
                    .Where(x => x.Status == QaReceiptAllocationStatuses.Posted)
                    .ToList();
                var activeSource = PoOrderCalc.RoundQty(active.Sum(x => x.SourceQty ?? x.Qty));
                var activeBase = IvQty.Round(active.Sum(x => x.Qty));
                var activeDelta = IvQty.Round(active.Sum(x => x.RoundingDeltaQty));
                var remainingSource = PoOrderCalc.RoundQty(maxSource - activeSource);
                if (remainingSource < need.PurQty)
                {
                    var shortfall = PoOrderCalc.RoundQty(need.PurQty - Math.Max(0m, remainingSource));
                    return FriendlyShortage(qaCase.CaseNo, poNo, need.Detail.PoLineNo, need.PurQty, shortfall, need.PurUom);
                }

                var newSourceTotal = PoOrderCalc.RoundQty(activeSource + need.PurQty);
                var actualBaseTotal = IvQty.Round(activeBase + need.StdQty);
                var normalizedBaseTotal = PoOrderCalc.ComputeStdQty(newSourceTotal, factor);
                var targetDelta = IvQty.Round(actualBaseTotal - normalizedBaseTotal);
                var lineDelta = IvQty.Round(targetDelta - activeDelta);

                grant.Allocations.Add(new QaReceiptAllocation
                {
                    CompanyCode = companyCode,
                    BranchCode = branchCode,
                    Qty = need.StdQty,
                    SourceQty = need.PurQty,
                    RoundingDeltaQty = lineDelta,
                    Status = QaReceiptAllocationStatuses.Posted,
                    BatchNo = need.Detail.BatchNo,
                    BatchDetailId = need.Detail.Id,
                    DocumentRevision = need.Detail.DocumentRevision,
                    PostedAtUtc = now
                });
                return null;
            }
            else
            {
                var activeBase = IvQty.Round(grant.Allocations
                    .Where(x => x.Status == QaReceiptAllocationStatuses.Posted)
                    .Sum(x => x.Qty));
                var remainingBase = IvQty.Round(grant.AcceptedQty - activeBase);
                if (remainingBase < need.StdQty)
                {
                    var shortfall = IvQty.Round(need.StdQty - Math.Max(0m, remainingBase));
                    return FriendlyShortage(qaCase.CaseNo, poNo, need.Detail.PoLineNo, need.StdQty, shortfall, need.StdUom);
                }

                grant.Allocations.Add(new QaReceiptAllocation
                {
                    CompanyCode = companyCode,
                    BranchCode = branchCode,
                    Qty = need.StdQty,
                    SourceQty = null,
                    RoundingDeltaQty = 0m,
                    Status = QaReceiptAllocationStatuses.Posted,
                    BatchNo = need.Detail.BatchNo,
                    BatchDetailId = need.Detail.Id,
                    DocumentRevision = need.Detail.DocumentRevision,
                    PostedAtUtc = now
                });
                return null;
            }
        }

        if (!matchedAny)
        {
            return $"Quality case {qaCase.CaseNo} does not match the lot on PO {poNo} line {need.Detail.PoLineNo}.";
        }

        return FriendlyShortage(qaCase.CaseNo, poNo, need.Detail.PoLineNo, need.StdQty, need.StdQty, need.StdUom);
    }

    private static async Task<QaReceiptGrant?> LockGrantAsync(
        AppDbContext db,
        long id,
        Dictionary<long, QaReceiptGrant> lockedGrants,
        CancellationToken cancellationToken)
    {
        if (lockedGrants.TryGetValue(id, out var cached))
        {
            return cached;
        }

        QaReceiptGrant? grant;
        if (db.Database.IsSqlServer())
        {
            grant = await db.QaReceiptGrants
                .FromSqlInterpolated($"SELECT * FROM dbo.QaReceiptGrant WITH (UPDLOCK, HOLDLOCK) WHERE UID = {id}")
                .AsTracking()
                .SingleOrDefaultAsync(cancellationToken);
        }
        else
        {
            grant = await db.QaReceiptGrants.FirstOrDefaultAsync(x => x.Uid == id, cancellationToken);
        }

        if (grant is not null)
        {
            await db.Entry(grant).Collection(x => x.Allocations).LoadAsync(cancellationToken);
            lockedGrants[id] = grant;
        }

        return grant;
    }

    private static string FriendlyShortage(
        string caseNo, string poNo, short? poLineNo, decimal requested, decimal shortfall, string uom) =>
        $"This goods receipt exceeds approved incoming quality case {caseNo}. "
        + $"PO {poNo} line {poLineNo} is short {shortfall:0.####} {uom} of the {requested:0.####} {uom} received. "
        + "Post only the accepted quantity.";

    private readonly record struct ReceiptNeed(
        IvTrxBatchDetail Detail,
        decimal StdQty,
        decimal PurQty,
        string StdUom,
        string PurUom);
}
