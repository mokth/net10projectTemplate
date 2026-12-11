using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.StockLedger;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.StockLedger;

/// <summary>Refuses totals whose relationship across ledger epochs has not been established.</summary>
internal static class StockValuationEpochGuard
{
    internal const string UnresolvedMessage =
        "Valuation is unavailable because retired and active ledger epochs both contain sealed valuation facts. Reconcile the ledger epochs before reporting or closing.";

    internal static async Task<bool> HasUnresolvedCrossEpochAsync(
        AppDbContext db, string company, string branch, CancellationToken cancellationToken)
    {
        var statuses = await db.StockLedgerEpochs.AsNoTracking()
            .Where(epoch => epoch.CompanyCode == company && epoch.BranchCode == branch
                && (epoch.Status == StockLedgerEpochStatuses.Active || epoch.Status == StockLedgerEpochStatuses.Retired)
                && db.StockValuationFacts.Any(fact => fact.CompanyCode == company && fact.BranchCode == branch
                    && fact.LedgerEpochId == epoch.Id && fact.StockPosting!.SealedAtUtc != null))
            .Select(epoch => epoch.Status)
            .Distinct()
            .ToListAsync(cancellationToken);

        return statuses.Contains(StockLedgerEpochStatuses.Active, StringComparer.OrdinalIgnoreCase)
            && statuses.Contains(StockLedgerEpochStatuses.Retired, StringComparer.OrdinalIgnoreCase);
    }
}
