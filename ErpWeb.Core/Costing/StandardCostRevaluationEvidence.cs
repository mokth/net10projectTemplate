using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.StockLedger;
using ErpWeb.Core.StockLedger.Costing;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.StockLedger;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Costing;

internal sealed record StandardCostRevaluationEvidence(
    string ItemCode,
    DateTime EffectiveAt,
    decimal Quantity,
    decimal CurrentValue,
    decimal ApprovedUnitCost,
    decimal TargetValue,
    decimal Adjustment,
    int Revision,
    string PreviewHash);

/// <summary>Read-only preview and under-lock recheck for the operator revaluation route.</summary>
internal static class StandardCostRevaluationEvidenceReader
{
    internal static async Task<StandardCostRevaluationEvidence> ReadAsync(
        AppDbContext db, string company, string branch, string itemCode, DateTime effectiveAt,
        bool lockSources, CancellationToken cancellationToken)
    {
        var item = itemCode.Trim();
        if (item.Length == 0)
            throw Error("Select an item before previewing Standard Cost revaluation.");

        if (lockSources && db.Database.IsSqlServer())
        {
            if (db.Database.CurrentTransaction is null)
                throw new InvalidOperationException("Revaluation source locks require the posting transaction.");
            // The coordinator already owns the branch lock. NOWAIT avoids waiting on another
            // writer that may itself need the branch; HOLDLOCK protects the checked ranges.
            await db.Database.ExecuteSqlInterpolatedAsync($@"
                SELECT [Id] FROM dbo.StockCostPolicyRevision WITH (UPDLOCK, HOLDLOCK, NOWAIT)
                WHERE [CompanyCode] = {company} AND [BranchCode] = {branch}", cancellationToken);
            await db.Database.ExecuteSqlInterpolatedAsync($@"
                SELECT [Id] FROM dbo.ItemStandardCostRevision WITH (UPDLOCK, HOLDLOCK, NOWAIT)
                WHERE [CompanyCode] = {company} AND [BranchCode] = {branch} AND [ItemCode] = {item}", cancellationToken);
            await db.Database.ExecuteSqlInterpolatedAsync($@"
                SELECT [Id] FROM dbo.StockCostState WITH (UPDLOCK, HOLDLOCK, NOWAIT)
                WHERE [CompanyCode] = {company} AND [BranchCode] = {branch}
                    AND [ItemCode] = {item} AND [CostMethod] = {StockCostMethods.Standard}", cancellationToken);
            await db.Database.ExecuteSqlInterpolatedAsync($@"
                SELECT [Id] FROM dbo.IvBalLoc WITH (UPDLOCK, HOLDLOCK, NOWAIT)
                WHERE [CompanyCode] = {company} AND [BranchCode] = {branch} AND [ICode] = {item}", cancellationToken);
        }

        if (await IvPeriodCloseGuard.EnsureOpenAsync(db, company, branch, effectiveAt, cancellationToken) is string periodError)
            throw new StockLedgerException(new(StockLedgerErrorCodes.ClosedPeriod, periodError));

        var method = await new StockCostMethodResolver().ResolveAsync(db, company, branch, effectiveAt, cancellationToken);
        if (!string.Equals(method, StockCostMethods.Standard, StringComparison.Ordinal))
            throw Error("This branch is not using Standard Cost for the selected date.");

        var decision = await CostingStateRepairEvaluator.EvaluateAsync(
            db, company, branch, item, StockCostMethods.Standard, null, cancellationToken);
        if (!decision.IsReconciled || decision.ActiveEpochId is null)
            throw Error(decision.BlockingReason ?? "Cost state and sealed valuation evidence do not reconcile.");
        if (await db.StockValuationFacts.AsNoTracking().AnyAsync(x =>
                x.CompanyCode == company && x.BranchCode == branch && x.ItemCode == item
                && x.CostMethod == StockCostMethods.Standard && x.LedgerEpochId != decision.ActiveEpochId
                && x.StockPosting!.SealedAtUtc != null, cancellationToken))
            throw Error("This item has valuation evidence in another ledger epoch. Reconcile it before revaluation.");

        var state = await db.StockCostStates.AsNoTracking().SingleOrDefaultAsync(x =>
            x.CompanyCode == company && x.BranchCode == branch && x.ItemCode == item
            && x.CostMethod == StockCostMethods.Standard, cancellationToken);
        if (state is null || state.OnHandBaseQty <= 0m)
            throw Error("The item has no positive Standard Cost stock to revalue.");

        var piles = await db.IvBalLocs.AsNoTracking()
            .Where(x => x.CompanyCode == company && x.BranchCode == branch && x.ICode == item)
            .OrderBy(x => x.Id)
            .Select(x => new { x.Id, x.WhCode, x.LocCode, x.LotNo, x.IStatus, x.StdUom, x.StdQty })
            .ToListAsync(cancellationToken);
        if (piles.Any(x => x.StdQty < 0m)
            || StockLedgerPrecision.Quantity(piles.Sum(x => x.StdQty)) != StockLedgerPrecision.Quantity(state.OnHandBaseQty))
            throw Error("Physical stock does not reconcile with the Standard Cost state. Investigate before revaluation.");
        var units = await db.StockValuationFacts.AsNoTracking()
            .Where(x => x.CompanyCode == company && x.BranchCode == branch && x.ItemCode == item
                && x.CostMethod == StockCostMethods.Standard && x.StockPosting!.SealedAtUtc != null)
            .Select(x => x.BaseUom).Distinct().ToArrayAsync(cancellationToken);
        if (units.Length != 1 || string.IsNullOrWhiteSpace(units[0])
            || piles.Any(x => x.StdQty != 0m && !string.Equals(x.StdUom?.Trim(), units[0].Trim(), StringComparison.OrdinalIgnoreCase)))
            throw Error("Physical stock and valuation use inconsistent base units. Investigate before revaluation.");

        var standard = await new ItemStandardCostResolver().ResolveAsync(
            db, company, branch, item, effectiveAt, cancellationToken);
        var revision = await db.ItemStandardCostRevisions.AsNoTracking().SingleAsync(x => x.Id == standard.Id, cancellationToken);
        if (string.IsNullOrWhiteSpace(revision.ApprovedBy) || revision.ApprovedAtUtc == default)
            throw Error("The Standard Cost revision is missing approval details. Check the approved revision before revaluation.");
        var later = await db.StockValuationFacts.AsNoTracking().AnyAsync(x =>
            x.CompanyCode == company && x.BranchCode == branch && x.ItemCode == item
            && x.EffectiveAt > effectiveAt, cancellationToken);
        if (later)
            throw new StockLedgerException(new(StockLedgerErrorCodes.BackdatedStockEvent,
                "Later valued movements exist. Refresh the preview before revaluation."));

        var quantity = StockLedgerPrecision.Quantity(state.OnHandBaseQty);
        var current = StockLedgerPrecision.Money(state.InventoryValue);
        var target = StockLedgerPrecision.Money(quantity * standard.TotalStandardCost);
        var adjustment = StockLedgerPrecision.Money(target - current);
        if (adjustment == 0m)
            throw Error("The item already has the approved Standard Cost value; no revaluation is needed.");

        var payload = JsonSerializer.Serialize(new
        {
            company, branch, item, effectiveAt, decision.PreviewHash, decision.ActiveEpochId,
            state.Id, state.LastPostingSequence, state.LastValuationFactId,
            state.OnHandBaseQty, state.InventoryValue,
            state.AverageUnitCost, state.CurrentUnitCost,
            StateVersion = Convert.ToHexString(state.RowVersion ?? []),
            StandardId = standard.Id, standard.Revision, standard.TotalStandardCost,
            revision.ApprovedBy, revision.ApprovedAtUtc,
            RevisionVersion = Convert.ToHexString(revision.RowVersion ?? []),
            BaseUom = units[0], Piles = piles
        });
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
        return new(item, effectiveAt, quantity, current, standard.TotalStandardCost,
            target, adjustment, standard.Revision, hash);
    }

    private static StockLedgerException Error(string message) =>
        new(new StockLedgerError(StockLedgerErrorCodes.LedgerMismatch, message));
}
