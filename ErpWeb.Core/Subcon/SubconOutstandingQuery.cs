using ErpWeb.Core.Inventory;
using ErpWeb.Model.Data;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Subcon;

public sealed record SubconOutstandingFilter
{
    public string? SearchText { get; init; }
    public string? SupplierCode { get; init; }
    public string View { get; init; } = "Outstanding";
    public DateTime Today { get; init; } = DateTime.Today;
    public int Skip { get; init; }
    public int Take { get; init; } = 20;
}

public sealed class SubconOutstandingRow
{
    public string DispatchDocNo { get; init; } = "";
    public int LineNo { get; init; }
    public string Key => $"{DispatchDocNo}:{LineNo}";
    public string SupplierCode { get; init; } = "";
    public string? SupplierName { get; init; }
    public string ItemCode { get; init; } = "";
    public string? ItemName { get; init; }
    public string Uom { get; init; } = "";
    public string? BaseUom { get; init; }
    public decimal Sent { get; init; }
    public decimal PostedBack { get; init; }
    public decimal InDrafts { get; init; }
    public decimal? AtSupplier { get; init; }
    public bool HasException { get; init; }
    public DateTime? DueDate { get; init; }
    public decimal CanReceiveNow => HasException ? 0m : Math.Max(0m, Sent - PostedBack - InDrafts);
}

public sealed class SubconOutstandingPage
{
    public IReadOnlyList<SubconOutstandingRow> Rows { get; init; } = [];
    public int TotalCount { get; init; }
}

/// <summary>Read-only, branch-scoped posted dispatch-line metrics. Draft receipts reserve
/// receiving capacity but never reduce physical custody. Posted balances are derived
/// from active allocation evidence, not from editable document quantities.</summary>
internal static class SubconOutstandingQuery
{
    public static async Task<SubconOutstandingPage> ReadAsync(AppDbContext db,
        InventoryTenantScope scope, SubconOutstandingFilter filter, CancellationToken ct)
    {
        var lines = db.SubconDispatchLines.AsNoTracking().Where(l =>
            l.Dispatch.CompanyCode == scope.CompanyCode && l.Dispatch.BranchCode == scope.BranchCode &&
            l.Dispatch.Status == SubconStatuses.Posted && l.Dispatch.Mode == SubconModes.Inventory);
        var search = filter.SearchText?.Trim();
        if (!string.IsNullOrWhiteSpace(search))
            lines = lines.Where(l => l.Dispatch.DocNo.Contains(search) ||
                l.Dispatch.SupplierCode.Contains(search) ||
                (l.Dispatch.SupplierName != null && l.Dispatch.SupplierName.Contains(search)) ||
                l.ItemCode.Contains(search) || (l.ItemName != null && l.ItemName.Contains(search)) ||
                (l.Dispatch.PoNo != null && l.Dispatch.PoNo.Contains(search)) ||
                l.ReceiptAllocations.Any(r => r.Receipt.DocNo.Contains(search)));
        var supplier = filter.SupplierCode?.Trim();
        if (!string.IsNullOrWhiteSpace(supplier))
            lines = lines.Where(l => l.Dispatch.SupplierCode == supplier);

        var receipts = db.SubconReceiptLines.AsNoTracking().Where(r =>
            r.Receipt.CompanyCode == scope.CompanyCode && r.Receipt.BranchCode == scope.BranchCode);
        var posted = receipts.Where(r => r.Receipt.Status == SubconStatuses.Posted)
            .GroupBy(r => r.DispatchLineId).Select(g => new
            {
                LineId = g.Key, Qty = g.Sum(r => r.Qty), BaseQty = g.Sum(r => r.BaseQty ?? 0m),
                MissingBase = g.Count(r => r.BaseQty == null || r.Uom != r.DispatchLine.Uom)
            });
        var drafts = receipts.Where(r => r.Receipt.Status == SubconStatuses.New)
            .GroupBy(r => r.DispatchLineId).Select(g => new { LineId = g.Key, Qty = g.Sum(r => r.Qty) });
        var allocations = db.SubconCustodyAllocations.AsNoTracking().Where(a =>
            a.CompanyCode == scope.CompanyCode && a.BranchCode == scope.BranchCode && a.IsActive &&
            a.PostingLink.CompanyCode == scope.CompanyCode && a.PostingLink.BranchCode == scope.BranchCode &&
            a.PostingLink.IsActive && a.PostingLink.PostingRole == SubconPostingRoles.Primary &&
            a.PostingLink.DocKind == SubconPostingDocKinds.Dispatch &&
            a.PostingLink.DocId == a.DispatchId &&
            a.PostingLink.DocumentRevision == a.Dispatch.DocumentRevision);

        var q = from l in lines
                join a in allocations on l.Uid equals a.DispatchLineId into aa
                from a in aa.DefaultIfEmpty()
                join p in posted on l.Uid equals p.LineId into pp
                from p in pp.DefaultIfEmpty()
                join d in drafts on l.Uid equals d.LineId into dd
                from d in dd.DefaultIfEmpty()
                let back = (decimal?)p.Qty ?? 0m
                let backBase = (decimal?)p.BaseQty ?? 0m
                let draft = (decimal?)d.Qty ?? 0m
                let custody = (decimal?)a.DispatchedBaseQty - a.ReturnedBaseQty - a.ConsumedBaseQty - a.ScrapBaseQty
                let open = l.Qty - back
                let due = l.PromisedReturnDate ?? l.Dispatch.PromisedReturnDate
                let anomaly = a == null || l.BaseQty == null || l.BaseUom == null ||
                    a.DispatchId != l.DispatchId || a.SupplierCode != l.Dispatch.SupplierCode ||
                    a.ItemCode != l.ItemCode || a.BaseUom != l.BaseUom ||
                    a.DispatchedBaseQty != l.BaseQty || a.ReturnedBaseQty != backBase ||
                    a.ConsumedBaseQty != 0m || a.ScrapBaseQty != 0m || custody < 0m ||
                    open < 0m || draft < 0m || draft > open || ((int?)p.MissingBase ?? 0) > 0 ||
                    ((open == 0m) != (custody == 0m))
                select new { l.Dispatch.DocNo, l.LineNo, l.Dispatch.SupplierCode, l.Dispatch.SupplierName,
                    l.ItemCode, l.ItemName, l.Uom, l.BaseUom, Sent = l.Qty, Back = back, Draft = draft,
                    Custody = custody, Open = open, Due = due, Anomaly = anomaly };

        var today = filter.Today.Date;
        q = filter.View switch
        {
            "Overdue" => q.Where(x => !x.Anomaly && x.Custody > 0m && x.Due < today),
            "Due Today" => q.Where(x => !x.Anomaly && x.Custody > 0m && x.Due == today),
            "No Due Date" => q.Where(x => !x.Anomaly && x.Custody > 0m && x.Due == null),
            "Exceptions" => q.Where(x => x.Anomaly),
            "History" => q.Where(x => !x.Anomaly && x.Custody == 0m && x.Open == 0m),
            _ => q.Where(x => x.Anomaly || x.Custody > 0m || x.Open > 0m)
        };
        var count = await q.CountAsync(ct);
        var rows = await q.OrderBy(x => x.Due == null).ThenBy(x => x.Due)
            .ThenBy(x => x.DocNo).ThenBy(x => x.LineNo)
            .Skip(Math.Max(0, filter.Skip)).Take(Math.Clamp(filter.Take, 1, 100))
            .Select(x => new SubconOutstandingRow
            {
                DispatchDocNo = x.DocNo, LineNo = x.LineNo, SupplierCode = x.SupplierCode,
                SupplierName = x.SupplierName, ItemCode = x.ItemCode, ItemName = x.ItemName,
                Uom = x.Uom, BaseUom = x.BaseUom, Sent = x.Sent, PostedBack = x.Back,
                InDrafts = x.Draft, AtSupplier = x.Custody, DueDate = x.Due, HasException = x.Anomaly
            }).ToListAsync(ct);
        return new SubconOutstandingPage { Rows = rows, TotalCount = count };
    }
}
