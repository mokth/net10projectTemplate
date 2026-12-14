using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Services;
using ErpWeb.Core.StockLedger;
using ErpWeb.Core.StockLedger.Costing;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.StockLedger;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Costing;

public sealed record StandardCostComponents(
    decimal Material, decimal Labour, decimal Machine, decimal Overhead, decimal Subcontract);

public sealed record StandardCostRevisionPreview(
    Guid RequestId, string CompanyCode, string BranchCode, string ItemCode, DateTime EffectiveAt,
    StandardCostComponents Components, decimal NewUnitCost, decimal Quantity, decimal CurrentValue,
    decimal TargetValue, decimal Adjustment, int Revision, string PreviewHash);

public sealed record StandardCostRevisionPreviewResult(bool Succeeded, StandardCostRevisionPreview? Preview, string? Message);
public sealed record StandardCostRevisionExecutionResult(bool Succeeded, bool WasReplay, long? StockPostingId, string? Message);

public interface IAuthorizedStandardCostRevisionService
{
    Task<StandardCostRevisionPreviewResult> PreviewAsync(string itemCode, StandardCostComponents components, CancellationToken cancellationToken = default);
    Task<StandardCostRevisionExecutionResult> ExecuteAsync(StandardCostRevisionPreview preview, string reason, CancellationToken cancellationToken = default);
}

/// <summary>Approves one current-day revision and its inventory revaluation in the same stock transaction.</summary>
public sealed class AuthorizedStandardCostRevisionService(
    IDbContextFactory<AppDbContext> dbFactory,
    IInventoryTenantContext tenant,
    IAccessRightService access,
    ICurrentDateService clock,
    IStockPostingCoordinator coordinator,
    IStockValueAdjustmentWriter adjustmentWriter) : IAuthorizedStandardCostRevisionService
{
    private const decimal MaxCost = 9999999999999.999999m;

    public async Task<StandardCostRevisionPreviewResult> PreviewAsync(
        string itemCode, StandardCostComponents components, CancellationToken cancellationToken = default)
    {
        if (!await CanViewAsync(cancellationToken))
            return new(false, null, "Not authorized to view Standard Cost changes.");
        var scope = tenant.TryBranchScope();
        if (scope?.BranchCode is null)
            return new(false, null, "A trusted company and branch are required.");
        if (!TryValidate(itemCode, components, out var item, out var total, out var error))
            return new(false, null, error);

        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            var evidence = await ReadEvidenceAsync(db, scope.CompanyCode, scope.BranchCode, item,
                clock.Now.Date, components, total, lockSources: false, cancellationToken);
            return new(true, new StandardCostRevisionPreview(Guid.NewGuid(), scope.CompanyCode,
                scope.BranchCode, item, evidence.EffectiveAt, components, total, evidence.Quantity,
                evidence.CurrentValue, evidence.TargetValue, evidence.Adjustment, evidence.NextRevision,
                evidence.PreviewHash), null);
        }
        catch (StockLedgerException ex) { return new(false, null, ex.Error.Message); }
        catch (SqlException ex) when (ex.Number is 1222 or 1205)
        {
            return new(false, null, "Another transaction is using the cost evidence. Retry the preview.");
        }
    }

    public async Task<StandardCostRevisionExecutionResult> ExecuteAsync(
        StandardCostRevisionPreview preview, string reason, CancellationToken cancellationToken = default)
    {
        if (!await CanViewAsync(cancellationToken)
            || !await access.CanAsync(MenuCodes.InventoryCostingCenter, PermissionCodes.RepairCost, cancellationToken)
            || !await access.CanAsync(MenuCodes.InventoryCostingCenter, PermissionCodes.Approve, cancellationToken))
            return new(false, false, null, "Not authorized to approve Standard Cost changes.");
        var scope = tenant.TryWriteScope();
        if (scope?.BranchCode is null || preview is null
            || !string.Equals(scope.CompanyCode, preview.CompanyCode, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(scope.BranchCode, preview.BranchCode, StringComparison.OrdinalIgnoreCase))
            return new(false, false, null, "The preview does not belong to the current company and branch.");
        if (preview.RequestId == Guid.Empty || preview.PreviewHash?.Length != 64
            || string.IsNullOrWhiteSpace(reason) || reason.Trim().Length > 250
            || !TryValidate(preview.ItemCode, preview.Components, out var item, out var total, out _)
            || total != preview.NewUnitCost)
            return new(false, false, null, "A valid preview and a reason of up to 250 characters are required.");

        var cleanReason = reason.Trim();
        var identity = preview.RequestId.ToString("N");
        var command = new StockPostingCommand
        {
            RequestId = preview.RequestId,
            CommandType = "STANDARD_COST_REVALUATION",
            SourceModule = "INVENTORY_COSTING",
            SourceDocumentType = "STANDARD_COST_REVALUATION",
            SourceDocumentId = identity,
            SourceDocumentNo = identity,
            DocumentRevision = 1,
            PostingRole = "PRIMARY",
            EffectiveAt = preview.EffectiveAt,
            ReasonCode = "STANDARD_COST_REVALUATION",
            ReasonText = cleanReason,
            Evidence = StockPostingFingerprint.Create(new { preview, cleanReason }, new { preview, cleanReason })
        };

        try
        {
            var result = await coordinator.ExecuteAsync(command, async (context, ct) =>
            {
                if (context.CompanyCode != scope.CompanyCode || context.BranchCode != scope.BranchCode
                    || context.UserId != scope.UserId || string.IsNullOrWhiteSpace(context.UserId)
                    || preview.EffectiveAt != clock.Now.Date)
                    throw Error("The company, branch, user or business day changed. Create a new preview.");
                var current = await ReadEvidenceAsync(context.Db, context.CompanyCode, context.BranchCode,
                    item, preview.EffectiveAt, preview.Components, total, lockSources: true, ct);
                if (!string.Equals(current.PreviewHash, preview.PreviewHash, StringComparison.Ordinal)
                    || current.Quantity != preview.Quantity || current.CurrentValue != preview.CurrentValue
                    || current.TargetValue != preview.TargetValue || current.Adjustment != preview.Adjustment
                    || current.NextRevision != preview.Revision)
                    throw Error("Stock or Standard Cost evidence changed. Create a new preview.");

                if (current.PreviousRevisionId is long previousId)
                {
                    var previous = await context.Db.ItemStandardCostRevisions.SingleAsync(x => x.Id == previousId, ct);
                    previous.EffectiveTo = preview.EffectiveAt;
                }
                var now = DateTime.UtcNow;
                context.Db.ItemStandardCostRevisions.Add(new ItemStandardCostRevision
                {
                    CompanyCode = context.CompanyCode, BranchCode = context.BranchCode, ItemCode = item,
                    EffectiveFrom = preview.EffectiveAt, MaterialCost = preview.Components.Material,
                    LabourCost = preview.Components.Labour, MachineCost = preview.Components.Machine,
                    OverheadCost = preview.Components.Overhead, SubcontractCost = preview.Components.Subcontract,
                    TotalStandardCost = total, Status = ItemStandardCostRevisionStatuses.Approved,
                    Revision = current.NextRevision, ApprovedBy = context.UserId, ApprovedAtUtc = now,
                    CreatedBy = context.UserId, CreatedAtUtc = now, Reason = cleanReason
                });
                await context.Db.SaveChangesAsync(ct);
                context.CostMethod = StockCostMethods.Standard;
                if (current.Adjustment != 0m)
                {
                    await adjustmentWriter.AppendAsync(context,
                    [new StockValueAdjustmentRequest(1, 0, item, current.BaseUom,
                        Math.Abs(current.Adjustment), current.Adjustment > 0m ? 1 : -1,
                        current.Adjustment > 0m ? "STANDARD_REVALUE_IN" : "STANDARD_REVALUE_OUT",
                        StockValuationSources.StandardRevaluation, SourceDocumentLine: "1")], ct);
                }
                if (preview.EffectiveAt != clock.Now.Date)
                    throw Error("The business day changed. Create a new preview.");
                return true;
            }, cancellationToken);
            return new(result.Succeeded, result.WasReplay, result.StockPostingId,
                result.Succeeded ? null : result.Error?.Message ?? "Standard Cost change did not complete.");
        }
        catch (SqlException ex) when (ex.Number is 1222 or 1205)
        {
            return new(false, false, null, "Another transaction is using the cost evidence. Retry the preview.");
        }
        catch (DbUpdateConcurrencyException)
        {
            return new(false, false, null, "Stock or Standard Cost changed. Create a new preview.");
        }
    }

    private async Task<bool> CanViewAsync(CancellationToken ct) =>
        await access.CanAsync(MenuCodes.InventoryCostingCenter, PermissionCodes.Access, ct)
        && await access.CanAsync(MenuCodes.InventoryCostingCenter, PermissionCodes.ViewCost, ct);

    private static bool TryValidate(string? itemCode, StandardCostComponents? components,
        out string item, out decimal total, out string error)
    {
        item = itemCode?.Trim() ?? string.Empty;
        total = 0m;
        error = "Enter an item and five non-negative costs with at most six decimal places.";
        if (item.Length is 0 or > 30 || components is null) return false;
        var values = new[] { components.Material, components.Labour, components.Machine, components.Overhead, components.Subcontract };
        if (values.Any(x => x < 0m || x > MaxCost || decimal.Round(x, 6) != x)) return false;
        try { total = values.Sum(); }
        catch (OverflowException) { return false; }
        return total <= MaxCost;
    }

    private sealed record Evidence(DateTime EffectiveAt, long? PreviousRevisionId, int NextRevision,
        string BaseUom, decimal Quantity, decimal CurrentValue, decimal TargetValue, decimal Adjustment, string PreviewHash);

    private static async Task<Evidence> ReadEvidenceAsync(AppDbContext db, string company, string branch,
        string item, DateTime date, StandardCostComponents components, decimal proposedCost,
        bool lockSources, CancellationToken ct)
    {
        if (lockSources && db.Database.IsSqlServer())
        {
            if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("Source locks require a transaction.");
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT [ICode] FROM dbo.IvStockMaster WITH (UPDLOCK,HOLDLOCK,NOWAIT) WHERE [CompanyCode]={company} AND [ICode]={item}", ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT [Id] FROM dbo.StockCostPolicyRevision WITH (UPDLOCK,HOLDLOCK,NOWAIT) WHERE [CompanyCode]={company} AND [BranchCode]={branch}", ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT [Id] FROM dbo.ItemStandardCostRevision WITH (UPDLOCK,HOLDLOCK,NOWAIT) WHERE [CompanyCode]={company} AND [BranchCode]={branch} AND [ItemCode]={item}", ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT [Id] FROM dbo.StockCostState WITH (UPDLOCK,HOLDLOCK,NOWAIT) WHERE [CompanyCode]={company} AND [BranchCode]={branch} AND [ItemCode]={item} AND [CostMethod]={StockCostMethods.Standard}", ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT [Id] FROM dbo.IvBalLoc WITH (UPDLOCK,HOLDLOCK,NOWAIT) WHERE [CompanyCode]={company} AND [BranchCode]={branch} AND [ICode]={item}", ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT [UID] FROM dbo.PrProductionBalLot WITH (UPDLOCK,HOLDLOCK,NOWAIT) WHERE [CompanyCode]={company} AND [BranchCode]={branch} AND [ItemCode]={item}", ct);
        }

        if (await IvPeriodCloseGuard.EnsureOpenAsync(db, company, branch, date, ct) is string periodError)
            throw Error(periodError);
        if (await StockValuationEpochGuard.HasUnresolvedCrossEpochAsync(db, company, branch, ct))
            throw Error("Ledger evidence is inconsistent. Reconcile it before changing Standard Cost.");
        var epochIds = await db.StockLedgerEpochs.AsNoTracking().Where(x => x.CompanyCode == company
            && x.BranchCode == branch && x.Status == StockLedgerEpochStatuses.Active)
            .Select(x => x.Id).Take(2).ToArrayAsync(ct);
        if (epochIds.Length != 1) throw Error("One active stock ledger is required.");
        if (await new StockCostMethodResolver().ResolveAsync(db, company, branch, date, ct) != StockCostMethods.Standard)
            throw Error("This branch is not using Standard Cost for today.");
        var master = await db.IvStockMasters.AsNoTracking().SingleOrDefaultAsync(x =>
            x.CompanyCode == company && x.ICode == item && x.IsActive && x.StockControl, ct);
        if (master is null || string.IsNullOrWhiteSpace(master.StdUom))
            throw Error("Select an active stock item with a base unit.");

        // Revisions are date-based. A revision effective today must not reclassify any earlier
        // stock, count or production evidence already recorded for this item on the same day.
        if (await db.StockValuationFacts.AsNoTracking().AnyAsync(x => x.CompanyCode == company
                && x.BranchCode == branch && x.ItemCode == item && x.EffectiveAt >= date, ct)
            || await db.IvTrxHistories.AsNoTracking().AnyAsync(x => x.CompanyCode == company
                && x.BranchCode == branch && x.ICode == item && x.TrxDtTime >= date, ct)
            || await (from basis in db.StockCountCostBases.AsNoTracking()
                      join line in db.IvStockCountLines.AsNoTracking() on basis.StockCountLineId equals line.Id
                      where basis.CompanyCode == company && basis.BranchCode == branch
                          && line.ICode == item && line.Header.CountDate >= date
                      select basis.Id).AnyAsync(ct)
            || await db.ProductionBalLotMovements.AsNoTracking().AnyAsync(x => x.MovementDate >= date
                && ((x.CompanyCode == company && x.BranchCode == branch && x.ItemCode == item)
                    || (x.ProductionBalLot!.CompanyCode == company && x.ProductionBalLot.BranchCode == branch
                        && x.ProductionBalLot.ItemCode == item)), ct))
            throw Error("This item has stock or production activity dated today or later. Change its Standard Cost on a later clear business day.");
        if (await db.ProductionBalLots.AsNoTracking().AnyAsync(x => x.CompanyCode == company
                && x.BranchCode == branch && x.ItemCode == item && (x.Qty != 0m || x.BaseQty != 0m || x.TotalCost != 0m), ct))
            throw Error("This item has an active production balance. Complete or reconcile it before changing Standard Cost.");

        var revisions = await db.ItemStandardCostRevisions.AsNoTracking()
            .Where(x => x.CompanyCode == company && x.BranchCode == branch && x.ItemCode == item)
            .OrderBy(x => x.Id).ToArrayAsync(ct);
        var approved = revisions.Where(x => x.Status == ItemStandardCostRevisionStatuses.Approved).ToArray();
        var covering = approved.Where(x => x.EffectiveFrom <= date && (x.EffectiveTo is null || x.EffectiveTo > date)).ToArray();
        if (covering.Length > 1 || approved.Any(x => x.EffectiveFrom >= date)
            || (covering.Length == 1 && covering[0].EffectiveTo is not null))
            throw Error("Standard Cost revisions overlap or a current/future revision already exists. Reconcile the revision history first.");
        var previous = covering.SingleOrDefault();
        if (previous is not null && (string.IsNullOrWhiteSpace(previous.ApprovedBy) || previous.ApprovedAtUtc == default))
            throw Error("The current Standard Cost revision is missing approval details.");
        if (previous is not null)
            await new ItemStandardCostResolver().ResolveAsync(db, company, branch, item, date, ct);
        if (revisions.Any(x => x.Revision == int.MaxValue)) throw Error("The Standard Cost revision number is exhausted.");
        var nextRevision = revisions.Length == 0 ? 1 : revisions.Max(x => x.Revision) + 1;
        var state = await db.StockCostStates.AsNoTracking().SingleOrDefaultAsync(x => x.CompanyCode == company
            && x.BranchCode == branch && x.ItemCode == item && x.CostMethod == StockCostMethods.Standard, ct);
        var piles = await db.IvBalLocs.AsNoTracking().Where(x => x.CompanyCode == company
                && x.BranchCode == branch && x.ICode == item).OrderBy(x => x.Id)
            .Select(x => new { x.Id, x.StdQty, x.StdUom, x.WhCode, x.LocCode, x.LotNo, x.IStatus, x.RowVersion }).ToArrayAsync(ct);
        var quantity = StockLedgerPrecision.Quantity(state?.OnHandBaseQty ?? 0m);
        var value = StockLedgerPrecision.Money(state?.InventoryValue ?? 0m);
        if (quantity < 0m || value < 0m || piles.Any(x => x.StdQty < 0m)
            || StockLedgerPrecision.Quantity(piles.Sum(x => x.StdQty)) != quantity
            || piles.Any(x => x.StdQty != 0m && !string.Equals(x.StdUom?.Trim(), master.StdUom.Trim(), StringComparison.OrdinalIgnoreCase)))
            throw Error("Physical stock does not reconcile with the Standard Cost state and base unit.");
        var hasFacts = await db.StockValuationFacts.AsNoTracking().AnyAsync(x => x.CompanyCode == company
            && x.BranchCode == branch && x.ItemCode == item, ct);
        if (previous is null && (quantity != 0m || value != 0m || hasFacts
            || await db.IvTrxHistories.AsNoTracking().AnyAsync(x => x.CompanyCode == company
                && x.BranchCode == branch && x.ICode == item && x.StockPostingId != null, ct)))
            throw Error("An approved current Standard Cost and reconciled stock are required before changing this item.");
        var emptyNewItem = previous is null && !hasFacts && quantity == 0m && value == 0m
            && (state is null || (state.AverageUnitCost == 0m && state.CurrentUnitCost == 0m
                && state.LastPostingSequence == 0 && state.LastValuationFactId is null));
        if (!emptyNewItem && (state is not null || hasFacts))
        {
            var decision = await CostingStateRepairEvaluator.EvaluateAsync(db, company, branch, item, StockCostMethods.Standard, null, ct);
            if (!decision.IsReconciled || decision.ActiveEpochId != epochIds[0])
                throw Error(decision.BlockingReason ?? "Cost state and valuation evidence do not reconcile.");
        }
        if (quantity == 0m && value != 0m) throw Error("Zero stock has a remaining value. Reconcile it first.");
        if (quantity > 0m)
        {
            var units = await db.StockValuationFacts.AsNoTracking().Where(x => x.CompanyCode == company
                && x.BranchCode == branch && x.ItemCode == item && x.CostMethod == StockCostMethods.Standard
                && x.StockPosting!.SealedAtUtc != null).Select(x => x.BaseUom).Distinct().ToArrayAsync(ct);
            if (units.Length != 1 || !string.Equals(units[0]?.Trim(), master.StdUom.Trim(), StringComparison.OrdinalIgnoreCase))
                throw Error("The valuation base unit does not match the item.");
        }
        decimal target;
        try { target = StockLedgerPrecision.Money(quantity * proposedCost); }
        catch (OverflowException) { throw Error("The proposed stock value is too large."); }
        if (target > MaxCost) throw Error("The proposed stock value is too large.");
        var adjustment = StockLedgerPrecision.Money(target - value);
        var hash = StockPostingFingerprint.Create(new
        {
            company, branch, item, date, components, proposedCost, Epoch = epochIds[0],
            master.StdUom, MasterVersion = Convert.ToHexString(master.RowVersion ?? []),
            Revisions = revisions.Select(x => new { x.Id, x.EffectiveFrom, x.EffectiveTo, x.Revision, x.Status,
                x.TotalStandardCost, x.MaterialCost, x.LabourCost, x.MachineCost, x.OverheadCost,
                x.SubcontractCost, x.ApprovedBy, x.ApprovedAtUtc, Version = Convert.ToHexString(x.RowVersion ?? []) }).ToArray(),
            State = state is null ? null : new { state.Id, state.OnHandBaseQty, state.InventoryValue,
                state.AverageUnitCost, state.CurrentUnitCost, state.LastPostingSequence, state.LastValuationFactId,
                Version = Convert.ToHexString(state.RowVersion ?? []) },
            Piles = piles.Select(x => new { x.Id, x.StdQty, x.StdUom, x.WhCode, x.LocCode, x.LotNo, x.IStatus,
                Version = Convert.ToHexString(x.RowVersion ?? []) }).ToArray(),
            quantity, value, target, adjustment, nextRevision
        }, new { }).RequestFingerprint;
        return new(date, previous?.Id, nextRevision, master.StdUom.Trim(), quantity, value, target, adjustment, hash);
    }

    private static StockLedgerException Error(string message) =>
        new(new StockLedgerError(StockLedgerErrorCodes.CostPolicyInvalid, message));
}
