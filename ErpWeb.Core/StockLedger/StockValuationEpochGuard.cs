using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.StockLedger;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.StockLedger;

/// <summary>Refuses totals whose relationship across ledger epochs has not been established.</summary>
internal static class StockValuationEpochGuard
{
    internal const string UnresolvedMessage =
        "Valuation is unavailable because ledger epochs or their sealed valuation history are ambiguous. Reconcile the ledger epochs before reporting or closing.";

    internal static async Task<bool> HasUnresolvedCrossEpochAsync(
        AppDbContext db, string company, string branch, CancellationToken cancellationToken)
    {
        var epochs = await db.StockLedgerEpochs.AsNoTracking()
            .Where(epoch => epoch.CompanyCode == company && epoch.BranchCode == branch)
            .Select(epoch => new
            {
                epoch.Id,
                epoch.Status,
                HasSealedFacts = db.StockValuationFacts.Any(fact =>
                    fact.CompanyCode == company && fact.BranchCode == branch
                    && fact.LedgerEpochId == epoch.Id && fact.StockPosting!.SealedAtUtc != null)
            })
            .ToListAsync(cancellationToken);

        var active = epochs.Where(epoch =>
            string.Equals(epoch.Status, StockLedgerEpochStatuses.Active, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (active.Length > 1)
            return true;

        var populated = epochs.Where(epoch => epoch.HasSealedFacts).ToArray();
        return populated.Length > 1
            || (active.Length == 1 && populated.Any(epoch => epoch.Id != active[0].Id));
    }
}
