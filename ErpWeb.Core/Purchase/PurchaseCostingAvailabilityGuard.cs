using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.StockLedger;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Purchase;

internal static class PurchaseCostingAvailabilityGuard
{
    internal static async Task<string?> EnsureLegacyAllowedAsync(
        AppDbContext db, string company, string branch, CancellationToken cancellationToken)
    {
        var active = await LockActiveEpochWithoutWaitingAsync(db, company, branch, cancellationToken);
        return active ? "Purchase costing services are unavailable for the active stock ledger. Contact your administrator before retrying." : null;
    }

    internal static async Task<bool> LockActiveEpochWithoutWaitingAsync(
        AppDbContext db, string company, string branch, CancellationToken cancellationToken)
    {
        bool active;
        if (db.Database.IsSqlServer())
        {
            // Hold the active-epoch key range until the transaction completes. Do not
            // wait on activation while purchase source records are already locked.
            var epochs = await db.StockLedgerEpochs.FromSqlInterpolated($@"SELECT * FROM dbo.StockLedgerEpoch WITH (UPDLOCK, HOLDLOCK, NOWAIT, INDEX(UQ_StockLedgerEpoch_ActiveBranch))
                WHERE CompanyCode = {company} AND BranchCode = {branch} AND Status = N'ACTIVE'")
                .AsNoTracking().ToArrayAsync(cancellationToken);
            active = epochs.Length != 0;
        }
        else
        {
            active = await db.StockLedgerEpochs.AsNoTracking().AnyAsync(x => x.CompanyCode == company
                && x.BranchCode == branch && x.Status == StockLedgerEpochStatuses.Active, cancellationToken);
        }
        return active;
    }
}
