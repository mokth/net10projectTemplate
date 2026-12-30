using ErpWeb.Core.Inventory;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Production;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Production;

public sealed class ProductionMaterialIssueDraftReservationReader : IProductionMaterialIssueDraftReservationReader
{
    public Task<IReadOnlyDictionary<int, decimal>> GetReservedBaseQtyByBalanceAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        long workOrderMaterialId,
        DateTime issueDate,
        int? excludeInventoryBatchNo = null,
        CancellationToken cancellationToken = default) =>
        ReadAsync(db, companyCode, branchCode, null, issueDate, excludeInventoryBatchNo, cancellationToken);

    public Task<IReadOnlyDictionary<int, decimal>> GetReservedBaseQtyForBalancesAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        IReadOnlyCollection<int> balanceIds,
        DateTime issueDate,
        int? excludeInventoryBatchNo = null,
        CancellationToken cancellationToken = default) =>
        ReadAsync(db, companyCode, branchCode, balanceIds, issueDate, excludeInventoryBatchNo, cancellationToken);

    private static async Task<IReadOnlyDictionary<int, decimal>> ReadAsync(
        AppDbContext db, string companyCode, string branchCode, IReadOnlyCollection<int>? balanceIds,
        DateTime issueDate, int? excludeInventoryBatchNo, CancellationToken cancellationToken)
    {
        if (balanceIds is { Count: 0 }) return new Dictionary<int, decimal>();

        var query = from line in db.ProductionMaterialIssueLines.AsNoTracking()
                          join link in db.ProductionPostingLinks.AsNoTracking() on line.PostingLinkId equals link.Uid
                          join batch in db.IvTrxBatches.AsNoTracking() on line.InventoryBatchId equals batch.Id
                          join detail in db.IvTrxBatchDetails.AsNoTracking() on line.InventoryBatchDetailId equals detail.Id
                          where line.CompanyCode == companyCode
                              && line.BranchCode == branchCode
                              && link.CommandType == ProductionPostingCommandTypes.MaterialIssuePost
                              && link.Status == ProductionPostingLinkStatuses.Draft
                              && batch.BatchStatus == IvBatchStatuses.New
                              && batch.DeletedAtUtc == null
                              && batch.TrxDtTime <= issueDate
                              && (!excludeInventoryBatchNo.HasValue || line.InventoryBatchNo != excludeInventoryBatchNo.Value)
                              && detail.FromBalLocId.HasValue
                    select new { BalanceId = detail.FromBalLocId!.Value, line.BaseQty };
        if (balanceIds is not null)
        {
            query = query.Where(x => balanceIds.Contains(x.BalanceId));
        }
        var rows = await query.ToListAsync(cancellationToken);

        return rows.GroupBy(x => x.BalanceId)
            .ToDictionary(x => x.Key, x => IvQty.Round(Math.Max(x.Sum(y => y.BaseQty), 0m)));
    }
}
