using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Quality;
using ErpWeb.Core.Numbering;
using ErpWeb.Core.Services;
using ErpWeb.Core.Sales;
using ErpWeb.Core.StockLedger;
using ErpWeb.Core.StockLedger.Costing;
using ErpWeb.Core.Transactions;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Planning;
using ErpWeb.Model.Entities.Production;
using ErpWeb.Model.Entities.StockLedger;
using ErpWeb.Model.Repositories.Inventory;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

using System.Globalization;

namespace ErpWeb.Core.Production;

public sealed partial class ProductionFinishedGoodReceiptService(
    IDbContextFactory<AppDbContext> factory, IInventoryTenantContext tenant, IAccessRightService access,
    ICurrentDateService clock, IRunningNumberService numbers, IBranchStockTransactionLock branchLock,
    IStockPostingCoordinator coordinator, IIvStockPostingRepository stock, IProductionStockWriter production,
    IIvInventoryHistoryWriter historyWriter,
    ISaDeliveryRequestFulfilmentService? deliveryRequestFulfilment = null,
    IQaFgAuthorization? qaFg = null,
    ILogger<ProductionFinishedGoodReceiptService>? logger = null,
    IQaPhysicalHoldAuthorization? qaPhysical = null) : IProductionFinishedGoodReceiptService
{
    internal static Action? TestHookBeforeQuickCreateIntentInsert;
    internal static Action? TestHookAfterQuickCreateCommit;

    private const string Menu = MenuCodes.PlanningFinishedGoodReceipt;
    private static IvMasterOperationResult<T> Fail<T>(string message, IvMasterErrorCode code = IvMasterErrorCode.Validation,
        ErpWeb.Core.Services.ErpOperatorError? operatorError = null) =>
        IvMasterOperationResult<T>.Fail(code, message, operatorError: operatorError);
    private async Task<InventoryTenantScope> ScopeAsync(string permission, CancellationToken ct)
    {
        if (!await access.CanAsync(Menu, PermissionCodes.Access, ct) || !await access.CanAsync(Menu, permission, ct))
            throw new FgException("Access denied.", IvMasterErrorCode.AccessDenied);
        return tenant.TryWriteScope() is { BranchCode: not null } scope ? scope
            : throw new FgException("A company, branch and user scope is required.", IvMasterErrorCode.InvalidScope);
    }
    private sealed class FgException(string message, IvMasterErrorCode code = IvMasterErrorCode.Validation) : Exception(message)
    { public IvMasterErrorCode Code { get; } = code; }
    private static string User(InventoryTenantScope s) => s.UserId.Length > 10 ? s.UserId[..10] : s.UserId;

    private async Task<IReadOnlyList<string>> ReconcileDeliveryRequestsAfterCommitAsync(
        long workOrderId,
        InventoryTenantScope scope,
        CancellationToken ct)
    {
        if (deliveryRequestFulfilment is null || workOrderId <= 0)
        {
            return [];
        }

        try
        {
            await using var lookupDb = await factory.CreateDbContextAsync(ct);
            var deliveryRequestIds = await lookupDb.PrWorkOrderDemandAllocations.AsNoTracking()
                .Where(x => x.WorkOrderId == workOrderId
                    && x.DeliveryRequestId > 0
                    && x.IsActive
                    && x.CompanyCode == scope.CompanyCode
                    && x.BranchCode == scope.BranchCode)
                .Select(x => x.DeliveryRequestId)
                .Distinct()
                .OrderBy(x => x)
                .ToListAsync(ct);

            var warnings = new List<string>();
            foreach (var deliveryRequestId in deliveryRequestIds)
            {
                var result = await deliveryRequestFulfilment.ReconcileAsync(deliveryRequestId, ct);
                if (!result.Succeeded)
                {
                    warnings.Add(
                        $"Delivery Request {deliveryRequestId} fulfilment synchronization was not completed: {result.Message ?? "Refresh Fulfilment to retry."}");
                }
            }

            return warnings;
        }
        catch (Exception ex)
        {
            logger?.LogWarning(
                ex,
                "Finished Good Receipt {WorkOrderId} committed, but Delivery Request fulfilment synchronization failed.",
                workOrderId);
            return ["Delivery Request fulfilment synchronization could not be completed. Refresh Fulfilment to retry."];
        }
    }
    private static void Version(ProductionFinishedGoodReceipt receipt, byte[] version)
    {
        if (version.Length == 0 || !receipt.RowVersion.SequenceEqual(version))
            throw new FgException("The receipt changed. Reload before continuing.", IvMasterErrorCode.Concurrency);
    }
    private static async Task<ProductionFinishedGoodReceipt> LoadAsync(AppDbContext db, InventoryTenantScope scope, int id, bool locked, CancellationToken ct)
    {
        var query = locked && db.Database.IsSqlServer()
            ? db.ProductionFinishedGoodReceiptRows.FromSqlInterpolated($"SELECT * FROM dbo.PrFinishedGoodReceipt WITH (UPDLOCK,HOLDLOCK) WHERE BatchId={id} AND CompanyCode={scope.CompanyCode} AND BranchCode={scope.BranchCode}")
            : db.ProductionFinishedGoodReceiptRows.Where(x => x.BatchId == id && x.CompanyCode == scope.CompanyCode && x.BranchCode == scope.BranchCode);
        var result = await query.Include(x => x.Batch).SingleOrDefaultAsync(ct)
            ?? throw new FgException("Finished Good Receipt was not found.", IvMasterErrorCode.NotFound);
        result.Sources = await db.ProductionFinishedGoodSourceRows
            .Where(x => x.BatchId == result.BatchId && x.DocumentRevision == result.DocumentRevision)
            .Include(x => x.Detail).OrderBy(x => x.Id).ToListAsync(ct);
        return result;
    }

    public async Task<IvMasterOperationResult<FinishedGoodReceiptPage>> SearchAsync(FinishedGoodReceiptQuery query, CancellationToken ct = default)
    {
        try
        {
            var scope = await ScopeAsync(PermissionCodes.Access, ct);
            await using var db = await factory.CreateDbContextAsync(ct);
            var rows = from r in db.ProductionFinishedGoodReceiptRows.AsNoTracking()
                join w in db.ProductionWorkOrders on r.WorkOrderId equals w.Uid
                where r.CompanyCode == scope.CompanyCode && r.BranchCode == scope.BranchCode && r.DeletedAtUtc == null
                select new { r, w.WorkOrderNo };
            var term = query.SearchText?.Trim();
            if (!string.IsNullOrWhiteSpace(term))
            {
                if (int.TryParse(term, out var batchNo))
                    rows = rows.Where(x => x.r.Batch.BatchNo == batchNo || x.WorkOrderNo.Contains(term)
                        || (x.r.Batch.RefNo != null && x.r.Batch.RefNo.Contains(term)));
                else
                    rows = rows.Where(x => x.WorkOrderNo.Contains(term)
                        || (x.r.Batch.RefNo != null && x.r.Batch.RefNo.Contains(term)));
            }
            if (!string.IsNullOrWhiteSpace(query.WorkOrderNo))
            {
                var wo = query.WorkOrderNo.Trim();
                rows = rows.Where(x => x.WorkOrderNo.Contains(wo));
            }
            if (!string.IsNullOrWhiteSpace(query.Status)) rows = rows.Where(x => x.r.Batch.BatchStatus == query.Status);
            if (query.WorkOrderId.HasValue) rows = rows.Where(x => x.r.WorkOrderId == query.WorkOrderId);
            var count = await rows.CountAsync(ct);
            var take = Math.Clamp(query.Take <= 0 ? 30 : query.Take, 1, 100);
            var page = await rows.OrderByDescending(x => x.r.BatchId).Skip(Math.Max(0, query.Skip)).Take(take)
                .Select(x => new { x.r.BatchId, x.r.Batch.BatchNo, x.WorkOrderNo, x.r.Batch.BatchStatus, x.r.Batch.TrxDtTime, x.r.RowVersion })
                .ToListAsync(ct);
            var ids = page.Select(x => x.BatchId).ToArray();
            var details = ids.Length == 0
                ? []
                : await (from s in db.ProductionFinishedGoodSourceRows.AsNoTracking()
                    join d in db.IvTrxBatchDetails.AsNoTracking() on s.DetailId equals d.Id
                    join current in db.ProductionFinishedGoodReceiptRows.AsNoTracking() on s.BatchId equals current.BatchId
                    where ids.Contains(s.BatchId) && s.DocumentRevision == current.DocumentRevision
                    select new { s.BatchId, d.ICode, d.ToLotNo, d.ToStdQty, d.ToStdUom, d.ToWarehouse }).ToListAsync(ct);
            var byBatch = details.ToLookup(x => x.BatchId);
            var result = page.Select(x =>
            {
                var lines = byBatch[x.BatchId].ToList();
                return new FinishedGoodReceiptSummary(x.BatchId, x.BatchNo, x.WorkOrderNo,
                    SummarizeCodes(lines.Select(l => l.ICode)),
                    SummarizeLots(lines.Select(l => l.ToLotNo)),
                    SummarizeQty(lines.Select(l => (l.ToStdQty, l.ToStdUom))),
                    SummarizeWarehouse(lines.Select(l => l.ToWarehouse)),
                    x.BatchStatus, x.TrxDtTime, x.RowVersion);
            }).ToList();
            return IvMasterOperationResult<FinishedGoodReceiptPage>.Ok(new(result, count));
        }
        catch (FgException e) { return Fail<FinishedGoodReceiptPage>(e.Message, e.Code); }
    }

    private static string SummarizeCodes(IEnumerable<string?> values)
    {
        var distinct = values.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        if (distinct.Count == 0) return "—";
        return distinct.Count == 1 ? distinct[0] : $"{distinct[0]} +{distinct.Count - 1}";
    }

    private static string SummarizeLots(IEnumerable<string?> values)
    {
        var distinct = values.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        if (distinct.Count == 0) return "—";
        return distinct.Count == 1 ? distinct[0] : $"{distinct[0]} +{distinct.Count - 1}";
    }

    private static string SummarizeWarehouse(IEnumerable<string?> values)
    {
        var distinct = values.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (distinct.Count == 0) return "—";
        return distinct.Count == 1 ? distinct[0] : "Multiple";
    }

    private static string SummarizeQty(IEnumerable<(decimal? Qty, string? Uom)> lines)
    {
        var uoms = lines.Select(x => x.Uom?.Trim()).Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (uoms.Count == 0) return "—";
        if (uoms.Count > 1) return "Multiple UOM";
        var total = IvQty.Round(lines.Sum(x => x.Qty ?? 0));
        return $"{total:n4} {uoms[0]}";
    }

    private static IQueryable<ProductionBalLot> EligibleSources(AppDbContext db, InventoryTenantScope scope) =>
        db.ProductionBalLots.Where(x => x.CompanyCode == scope.CompanyCode && x.BranchCode == scope.BranchCode
            && x.BaseQty > 0 && x.BalanceStage == "FG_STAGING" && x.StockStatusCode == "AVAILABLE"
            && x.ProducingRouteStepId != null && x.WorkOrderOperationId != null
            && x.OutputType == PrRouteOutputTypes.FinishedGoods
            && x.WorkOrder!.Status != ProductionWorkOrderStatuses.Cancelled
            && x.WorkOrderOperation!.IsFinalOperation
            && !db.ProductionWorkOrderRouteSteps.Any(r => r.WorkOrderId == x.WorkOrderId && r.StageSequence > x.ProducingRouteStep!.StageSequence)
            && db.IvStockMasters.Any(m => m.CompanyCode == scope.CompanyCode && m.ICode == x.ItemCode && m.IsActive && m.StockControl));

    public Task<IvMasterOperationResult<FinishedGoodSourceFilterOptions>> GetSourceFilterOptionsAsync(CancellationToken ct = default)
        => GetSourceFilterOptionsCoreAsync(null, ct);

    public Task<IvMasterOperationResult<FinishedGoodSourceFilterOptions>> GetSourceFilterOptionsAsync(long workOrderId, CancellationToken ct = default)
        => GetSourceFilterOptionsCoreAsync(workOrderId, ct);

    private async Task<IvMasterOperationResult<FinishedGoodSourceFilterOptions>> GetSourceFilterOptionsCoreAsync(long? workOrderId, CancellationToken ct)
    {
        try
        {
            var scope = await ScopeAsync(PermissionCodes.Access, ct);
            await using var db = await factory.CreateDbContextAsync(ct);
            var lotsQuery = EligibleSources(db, scope).AsNoTracking();
            if (workOrderId.HasValue)
                lotsQuery = lotsQuery.Where(x => x.WorkOrderId == workOrderId.Value);
            var lots = await lotsQuery
                .Select(x => new { x.WorkOrderNo, ProductCode = x.WorkOrder!.ProductCode, x.WorkOrder.ProductDescription, x.WorkCentreCode, x.ProcessCode, x.ItemCode })
                .ToListAsync(ct);
            static IReadOnlyList<ProductionOutputChoice> DistinctChoices(IEnumerable<(string Code, string Label)> rows) =>
                rows.Where(x => !string.IsNullOrWhiteSpace(x.Code))
                    .DistinctBy(x => x.Code, StringComparer.OrdinalIgnoreCase)
                    .OrderBy(x => x.Code, StringComparer.OrdinalIgnoreCase)
                    .Select(x => new ProductionOutputChoice(x.Code, x.Label))
                    .ToList();
            return IvMasterOperationResult<FinishedGoodSourceFilterOptions>.Ok(new()
            {
                WorkOrders = DistinctChoices(lots.Select(x => (x.WorkOrderNo,
                    string.IsNullOrWhiteSpace(x.ProductCode) ? x.WorkOrderNo : $"{x.WorkOrderNo} — {x.ProductCode}"))),
                WorkCentres = DistinctChoices(lots.Select(x => (x.WorkCentreCode ?? "", x.WorkCentreCode ?? ""))),
                Processes = DistinctChoices(lots.Select(x => (x.ProcessCode ?? "", x.ProcessCode ?? ""))),
                Items = DistinctChoices(lots.Select(x => (x.ItemCode, x.ItemCode))),
            });
        }
        catch (FgException e) { return Fail<FinishedGoodSourceFilterOptions>(e.Message, e.Code); }
    }

    public async Task<IvMasterOperationResult<FinishedGoodSourcePage>> SearchSourcesAsync(FinishedGoodSourceQuery query, CancellationToken ct = default)
    {
        try
        {
            var scope = await ScopeAsync(PermissionCodes.Access, ct);
            var costs = await access.CanAsync(Menu, PermissionCodes.ViewCost, ct);
            await using var db = await factory.CreateDbContextAsync(ct);
            var rows = EligibleSources(db, scope).AsNoTracking();
            if (query.WorkOrderId.HasValue) rows = rows.Where(x => x.WorkOrderId == query.WorkOrderId);
            if (!string.IsNullOrWhiteSpace(query.WorkOrderNo))
            {
                var wo = query.WorkOrderNo.Trim();
                rows = rows.Where(x => x.WorkOrderNo == wo);
            }
            if (!string.IsNullOrWhiteSpace(query.WorkCentreCode))
            {
                var wc = query.WorkCentreCode.Trim();
                rows = rows.Where(x => x.WorkCentreCode == wc);
            }
            if (!string.IsNullOrWhiteSpace(query.ProcessCode))
            {
                var process = query.ProcessCode.Trim();
                rows = rows.Where(x => x.ProcessCode == process);
            }
            if (!string.IsNullOrWhiteSpace(query.ItemCode))
            {
                var item = query.ItemCode.Trim();
                rows = rows.Where(x => x.ItemCode == item);
            }
            if (!string.IsNullOrWhiteSpace(query.SearchText))
            {
                var text = query.SearchText.Trim();
                rows = rows.Where(x => x.WorkOrderNo.Contains(text) || x.ItemCode.Contains(text)
                    || x.LotNo.Contains(text) || (x.PhysicalLotNo != null && x.PhysicalLotNo.Contains(text)));
            }
            var count = await rows.CountAsync(ct);
            var take = Math.Clamp(query.Take <= 0 ? 20 : query.Take, 1, 100);
            var lots = await rows.OrderBy(x => x.WorkOrderNo).ThenBy(x => x.WorkCentreCode).ThenBy(x => x.ProcessCode)
                .ThenBy(x => x.ItemCode).ThenBy(x => x.Uid)
                .Skip(Math.Max(0, query.Skip)).Take(take).ToListAsync(ct);
            var itemCodes = lots.Select(x => x.ItemCode).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var lotControl = itemCodes.Length == 0
                ? new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
                : await db.IvStockMasters.AsNoTracking()
                    .Where(m => m.CompanyCode == scope.CompanyCode && itemCodes.Contains(m.ICode))
                    .ToDictionaryAsync(m => m.ICode, m => m.LotControl, StringComparer.OrdinalIgnoreCase, ct);
            var result = new List<FinishedGoodSourceRow>();
            foreach (var lot in lots)
            {
                var error = await SourceReadinessAsync(db, lot, ct);
                lotControl.TryGetValue(lot.ItemCode, out var controlled);
                result.Add(new(lot.Uid, lot.WorkOrderId, lot.WorkOrderNo, lot.ItemCode, lot.PhysicalLotNo ?? lot.LotNo,
                    lot.Uom, lot.Qty, lot.WorkCentreCode, lot.ProcessCode, controlled,
                    costs && error is null ? lot.TotalCost : null, error ?? "Ready"));
            }
            return IvMasterOperationResult<FinishedGoodSourcePage>.Ok(new(result, count));
        }
        catch (FgException e) { return Fail<FinishedGoodSourcePage>(e.Message, e.Code); }
    }

    private static Task<string?> SourceReadinessAsync(AppDbContext db, ProductionBalLot lot, CancellationToken ct)
        => ProductionCostReadiness.FinishedGoodSourceError(db, lot, ct);

    public async Task<IvMasterOperationResult<FinishedGoodReceiptDocument>> GetAsync(int id, CancellationToken ct = default)
    {
        try
        {
            var scope = await ScopeAsync(PermissionCodes.Access, ct);
            await using var db = await factory.CreateDbContextAsync(ct);
            return IvMasterOperationResult<FinishedGoodReceiptDocument>.Ok(await MapAsync(db, await LoadAsync(db, scope, id, false, ct), ct));
        }
        catch (FgException e) { return Fail<FinishedGoodReceiptDocument>(e.Message, e.Code); }
    }

    private static async Task<bool> PostedCostEvidenceUnresolvedAsync(
        AppDbContext db, ProductionFinishedGoodReceipt receipt, CancellationToken ct)
    {
        if (receipt.PostingId is not long postingId
            || await StockValuationEpochGuard.HasUnresolvedCrossEpochAsync(db, receipt.CompanyCode, receipt.BranchCode, ct))
            return true;
        var activeEpochs = await db.StockLedgerEpochs.AsNoTracking()
            .Where(x => x.CompanyCode == receipt.CompanyCode && x.BranchCode == receipt.BranchCode
                && x.Status == StockLedgerEpochStatuses.Active)
            .Select(x => x.Id).Take(2).ToArrayAsync(ct);
        if (activeEpochs.Length != 1) return true;

        var sourceId = receipt.BatchId.ToString(CultureInfo.InvariantCulture);
        return !await db.StockPostings.AsNoTracking().AnyAsync(x => x.Id == postingId
            && x.CompanyCode == receipt.CompanyCode && x.BranchCode == receipt.BranchCode
            && x.LedgerEpochId == activeEpochs[0] && x.SealedAtUtc != null
            && x.SourceModule == "PRODUCTION" && x.SourceDocumentType == ProductionDocumentTypes.FinishedGoodReceipt
            && x.SourceDocumentId == sourceId && x.DocumentRevision == receipt.DocumentRevision
            && x.PostingRole == "PRIMARY", ct);
    }

    private async Task<FinishedGoodReceiptDocument> MapAsync(AppDbContext db, ProductionFinishedGoodReceipt r, CancellationToken ct)
    {
        var costs = await access.CanAsync(Menu, PermissionCodes.ViewCost, ct);
        var suppressPostedCost = costs && r.Batch.BatchStatus == IvBatchStatuses.Posted
            && await PostedCostEvidenceUnresolvedAsync(db, r, ct);
        var order = await db.ProductionWorkOrders.SingleAsync(x => x.Uid == r.WorkOrderId, ct);
        var result = new FinishedGoodReceiptDocument { Id = r.BatchId, BatchNo = r.Batch.BatchNo, WorkOrderId = r.WorkOrderId,
            WorkOrderNo = order.WorkOrderNo, Status = r.Batch.BatchStatus, EffectiveDate = r.Batch.TrxDtTime, RefNo = r.Batch.RefNo,
            Remarks = r.Batch.Remarks, Revision = r.DocumentRevision, RowVersion = r.RowVersion, PostingId = r.PostingId,
            ReversalPostingId = r.ReversalPostingId, CorrectedBatchId = r.CorrectedBatchId, CanViewCost = costs };
        if (costs && suppressPostedCost)
            result.Warnings.Add("Posted cost is unavailable because the stock ledger evidence is inconsistent. Reconcile the ledger before using this amount.");
        var postedFacts = new Dictionary<long, ProductionFinishedGoodFact>();
        var postedCosts = new Dictionary<long, ProductionEffectiveCost>();
        if (costs && r.Batch.BatchStatus == IvBatchStatuses.Posted)
        {
            if (r.PostingId is not long activePostingId)
                throw new FgException("The posted FG receipt has no active posting identity.");
            var facts = await db.ProductionFinishedGoodFactRows.AsNoTracking()
                .Where(x => x.BatchId == r.BatchId && x.StockPostingId == activePostingId
                    && x.ReversesFactId == null).ToArrayAsync(ct);
            var activeSources = r.Sources.Where(x => x.DocumentRevision == r.DocumentRevision)
                .ToDictionary(x => x.Id);
            if (facts.Length != activeSources.Count
                || facts.Any(x => !activeSources.ContainsKey(x.SourceId))
                || facts.Select(x => x.SourceId).Distinct().Count() != facts.Length)
                throw new FgException("The posted FG receipt has incomplete effective cost evidence.");
            var movementIds = facts.Select(x => x.ProductionMovementId).ToArray();
            var movements = await db.ProductionBalLotMovements.AsNoTracking()
                .Where(x => movementIds.Contains(x.Uid)).ToDictionaryAsync(x => x.Uid, ct);
            if (movements.Count != facts.Length || facts.Any(x =>
                    !movements.TryGetValue(x.ProductionMovementId, out var movement)
                    || movement.ProductionBalLotId != activeSources[x.SourceId].ProductionBalLotId
                    || movement.StockPostingId != activePostingId
                    || movement.BaseQty != x.BaseQty || movement.TotalCost != x.TotalValue))
                throw new FgException("The posted FG receipt movement does not match its original fact.");
            postedFacts = facts.ToDictionary(x => x.SourceId);
            if (!suppressPostedCost)
                postedCosts = (await ProductionEffectiveCostResolver.ResolveAsync(db,
                    r.CompanyCode, r.BranchCode, movementIds, ct))
                    .ToDictionary(x => x.Key, x => x.Value);
        }
        foreach (var s in r.Sources.Where(x => x.DocumentRevision == r.DocumentRevision).OrderBy(x => x.Id))
        {
            var lot = await db.ProductionBalLots.SingleAsync(x => x.Uid == s.ProductionBalLotId, ct);
            var error = await SourceReadinessAsync(db, lot, ct);
            if (r.Batch.BatchStatus == "NEW" && error is not null) result.ReadinessErrors.Add(error);
            decimal? value = null;
            if (costs && r.Batch.BatchStatus == IvBatchStatuses.Posted)
            {
                if (!suppressPostedCost)
                {
                    if (!postedFacts.TryGetValue(s.Id, out var fact)
                        || !postedCosts.TryGetValue(fact.ProductionMovementId, out var effective))
                        throw new FgException("The posted FG receipt has incomplete effective cost evidence.");
                    value = effective.TotalCost;
                }
            }
            else if (costs && error is null && lot.BaseQty > 0) value = StockLedgerPrecision.Money(lot.TotalCost * s.BaseQty / lot.BaseQty);
            var item = await db.IvStockMasters.AsNoTracking()
                .SingleAsync(x => x.CompanyCode == r.CompanyCode && x.ICode == lot.ItemCode, ct);
            result.Lines.Add(new() { SourceId = s.Id, ProductionBalLotId = lot.Uid, ItemCode = lot.ItemCode,
                SourceLot = lot.PhysicalLotNo ?? lot.LotNo, WorkCentre = lot.WorkCentreCode, Process = lot.ProcessCode,
                AvailableQty = lot.Qty, Quantity = s.RequestedQty, SourceUom = s.SourceUom, DestinationQty = s.Detail.ToStdQty ?? 0,
                DestinationUom = s.DestinationUom, Warehouse = s.Detail.ToWarehouse ?? "", Location = s.Detail.ToLocation ?? "",
                LotNo = s.Detail.ToLotNo ?? "", ExpiryDate = s.Detail.ExpiryDate, LotControl = item.LotControl, TotalValue = value });
        }
        return result;
    }

    public async Task<IvMasterOperationResult<FinishedGoodReceiptDocument>> SaveAsync(FinishedGoodReceiptSaveRequest request, CancellationToken ct = default)
    {
        var result = await SaveCoreAsync(request, ct);
        if (!result.Succeeded || result.Data is null)
            return Fail<FinishedGoodReceiptDocument>(result.Message ?? "Unable to save Finished Good Receipt.", result.ErrorCode, result.OperatorError);
        if (result.Data.WasDeletedAfterCommit || result.Data.CurrentDocument is null)
            return Fail<FinishedGoodReceiptDocument>(
                "The Finished Good Receipt created for this CreateRequestId was deleted after creation; manual reconciliation is required.",
                IvMasterErrorCode.Concurrency);
        return IvMasterOperationResult<FinishedGoodReceiptDocument>.Ok(result.Data.CurrentDocument);
    }

    public Task<IvMasterOperationResult<FinishedGoodReceiptQuickCreateResult>> SaveWithDurableIntentAsync(
        FinishedGoodReceiptSaveRequest request, CancellationToken ct = default)
        => SaveCoreAsync(request, ct);

    private static string CreateFgRequestFingerprint(FinishedGoodReceiptSaveRequest request)
    {
        var lines = (request.Lines ?? [])
            .Select(x => new
            {
                x.ProductionBalLotId,
                Quantity = IvQty.Round(x.Quantity),
                Warehouse = (x.Warehouse ?? string.Empty).Trim(),
                Location = (x.Location ?? string.Empty).Trim(),
                LotNo = (x.LotNo ?? string.Empty).Trim(),
                ExpiryDate = x.ExpiryDate?.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty,
            })
            .ToArray();
        return StockPostingFingerprint.Create(new
        {
            Version = 1,
            request.WorkOrderId,
            EffectiveDateTicks = request.EffectiveDate.Ticks,
            RefNo = (request.RefNo ?? string.Empty).Trim(),
            Remarks = (request.Remarks ?? string.Empty).Trim(),
            Lines = lines,
        }, new { }).RequestFingerprint;
    }

    private static Task<ProductionQuickEntryCreateIntent?> FindQuickFgIntentAsync(
        AppDbContext db, InventoryTenantScope scope, string createRequestId, CancellationToken ct) =>
        db.ProductionQuickEntryCreateIntents.AsNoTracking().SingleOrDefaultAsync(x =>
            x.CompanyCode == scope.CompanyCode
            && x.BranchCode == scope.BranchCode
            && x.DocumentKind == ProductionQuickEntryDocumentKinds.FgReceipt
            && x.CreateRequestId == createRequestId, ct);

    private async Task<IvMasterOperationResult<FinishedGoodReceiptQuickCreateResult>> BuildQuickFgReplayResultAsync(
        AppDbContext db,
        InventoryTenantScope scope,
        ProductionQuickEntryCreateIntent intent,
        string requestFingerprint,
        CancellationToken ct)
    {
        if (!string.Equals(intent.RequestFingerprint, requestFingerprint, StringComparison.Ordinal))
            return Fail<FinishedGoodReceiptQuickCreateResult>(
                "CreateRequestId was already used with a different Finished Good Receipt payload.",
                IvMasterErrorCode.Concurrency);

        var receiptId = checked((int)intent.AuthoritativeDocumentId);
        var existingRow = await db.ProductionFinishedGoodReceiptRows
            .Include(x => x.Batch)
            .SingleOrDefaultAsync(x =>
                x.BatchId == receiptId
                && x.CompanyCode == scope.CompanyCode
                && x.BranchCode == scope.BranchCode, ct);
        if (existingRow is null)
        {
            return IvMasterOperationResult<FinishedGoodReceiptQuickCreateResult>.Ok(new FinishedGoodReceiptQuickCreateResult
            {
                WasReplay = true,
                AuthoritativeDocumentId = receiptId,
                AuthoritativeDocumentNo = intent.AuthoritativeDocumentNo,
                OriginalDocumentRevision = intent.OriginalDocumentRevision,
                OriginalRowVersion = intent.OriginalRowVersion.ToArray(),
                CurrentDocument = null,
                WasDeletedAfterCommit = true,
                WasChangedAfterCommit = true,
            });
        }

        existingRow.Sources = await db.ProductionFinishedGoodSourceRows
            .Where(x => x.BatchId == existingRow.BatchId && x.DocumentRevision == existingRow.DocumentRevision)
            .Include(x => x.Detail)
            .OrderBy(x => x.Id)
            .ToListAsync(ct);
        var current = await MapAsync(db, existingRow, ct);
        var changedAfterCommit = !string.Equals(current.Status, IvBatchStatuses.New, StringComparison.Ordinal)
            || existingRow.DeletedAtUtc is not null
            || existingRow.Batch.DeletedAtUtc is not null
            || current.Revision != intent.OriginalDocumentRevision
            || !current.RowVersion.SequenceEqual(intent.OriginalRowVersion);

        return IvMasterOperationResult<FinishedGoodReceiptQuickCreateResult>.Ok(new FinishedGoodReceiptQuickCreateResult
        {
            WasReplay = true,
            AuthoritativeDocumentId = receiptId,
            AuthoritativeDocumentNo = intent.AuthoritativeDocumentNo,
            OriginalDocumentRevision = intent.OriginalDocumentRevision,
            OriginalRowVersion = intent.OriginalRowVersion.ToArray(),
            CurrentDocument = current,
            WasDeletedAfterCommit = false,
            WasChangedAfterCommit = changedAfterCommit,
        });
    }

    private async Task<IvMasterOperationResult<FinishedGoodReceiptQuickCreateResult>> SaveCoreAsync(FinishedGoodReceiptSaveRequest request, CancellationToken ct)
    {
        InventoryTenantScope? resolvedScope = null;
        string? createToken = null;
        string? createFingerprint = null;
        try
        {
            var scope = await ScopeAsync(request.Id == 0 ? PermissionCodes.Add : PermissionCodes.Edit, ct);
            resolvedScope = scope;
            if (request.CreateRequestId.HasValue)
            {
                if (request.CreateRequestId.Value == Guid.Empty)
                    throw new FgException("CreateRequestId cannot be an empty GUID.");
                if (request.Id != 0)
                    throw new FgException("CreateRequestId can only be supplied when creating a new Finished Good Receipt.");
                if (request.EffectiveDate == default)
                    throw new FgException("An explicit effective date/time is required for tokenized Finished Good Receipt creation.");
                createToken = request.CreateRequestId.Value.ToString("N");
                createFingerprint = CreateFgRequestFingerprint(request);
            }
            if (request.Lines.Count == 0 || request.Lines.Count > 200) throw new FgException("Enter between one and 200 source lines.");
            var date = request.EffectiveDate == default ? clock.Now : request.EffectiveDate;
            var requestedRefNo = request.RefNo?.Trim();
            if (requestedRefNo?.Length > 30 || request.Remarks?.Length > 200) throw new FgException("Reference is limited to 30 and remarks to 200 characters.");
            await using var db = await factory.CreateDbContextAsync(ct);
            if (createToken is not null && request.QuickEntryActionId is long actionId)
            {
                var actionValid = await db.ProductionQuickEntryActions.AsNoTracking().AnyAsync(x =>
                    x.Uid == actionId
                    && x.CompanyCode == scope.CompanyCode
                    && x.BranchCode == scope.BranchCode
                    && x.DocumentKind == ProductionQuickEntryDocumentKinds.FgReceipt
                    && x.CreateRequestId == createToken, ct);
                if (!actionValid)
                    throw new FgException("Quick-entry action context is invalid or does not match this CreateRequestId.");
            }
            db.FinishedGoodReceiptWrite = true;
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await branchLock.AcquireAsync(db, scope.CompanyCode, scope.BranchCode!, ct);
            if (createToken is not null)
            {
                var existingIntent = await FindQuickFgIntentAsync(db, scope, createToken, ct);
                if (existingIntent is not null)
                {
                    await tx.CommitAsync(ct);
                    return await BuildQuickFgReplayResultAsync(db, scope, existingIntent, createFingerprint!, ct);
                }
            }
            if (await IvPeriodCloseGuard.EnsureOpenAsync(db, scope.CompanyCode, scope.BranchCode!, date, ct)
                is string periodError) throw new FgException(periodError);
            var order = await db.ProductionWorkOrders.SingleOrDefaultAsync(x => x.Uid == request.WorkOrderId && x.CompanyCode == scope.CompanyCode && x.BranchCode == scope.BranchCode, ct)
                ?? throw new FgException("Work Order was not found.");
            if (order.Status == ProductionWorkOrderStatuses.Cancelled) throw new FgException("Cancelled Work Orders cannot be received.");
            ProductionFinishedGoodReceipt r;
            if (request.Id == 0)
            {
                r = new() { CompanyCode = scope.CompanyCode, BranchCode = scope.BranchCode!, WorkOrderId = order.Uid,
                    RowVersion = createToken is not null && !db.Database.IsSqlServer() ? [0, 0, 0, 0, 0, 0, 0, 1] : [],
                    Batch = new() { CompanyCode = scope.CompanyCode, BranchCode = scope.BranchCode!,
                        BatchNo = await numbers.GetNextAsync(db, scope.CompanyCode, RunningNumberKeys.IvBatch, ct), TrxType = IvTrxTypes.FinishedGoods,
                        BatchStatus = "NEW", CreatedDate = clock.Now, CreatedBy = User(scope) } };
                db.ProductionFinishedGoodReceiptRows.Add(r);
            }
            else
            {
                r = await LoadAsync(db, scope, request.Id, true, ct); Version(r, request.ExpectedVersion);
                if (r.DeletedAtUtc is not null || r.Batch.DeletedAtUtc is not null)
                    throw new FgException(TransactionLifecycleGuard.ArchivedError(r.DeletedAtUtc ?? r.Batch.DeletedAtUtc, "This receipt")!);
                if (r.Batch.BatchStatus != "NEW") throw new FgException("Only NEW receipts can be edited.");
                db.ProductionFinishedGoodSourceRows.RemoveRange(r.Sources);
                db.IvTrxBatchDetails.RemoveRange(r.Sources.Select(x => x.Detail));
                r.Sources.Clear();
            }
            var resolvedRefNo = string.IsNullOrWhiteSpace(requestedRefNo)
                ? r.Batch.BatchNo.ToString(CultureInfo.InvariantCulture)
                : requestedRefNo;
            r.WorkOrderId = order.Uid; r.Batch.TrxDtTime = date; r.Batch.RefNo = resolvedRefNo; r.Batch.Remarks = request.Remarks?.Trim();
            // Header-only and line-only edits must also advance the receipt's
            // rowversion, which is the token checked by posting and rollback.
            if (request.Id != 0)
                db.Entry(r).Property(x => x.WorkOrderId).IsModified = true;
            r.Batch.ModifiedDate = clock.Now; r.Batch.ModifiedBy = User(scope);
            short lineNo = 0;
            var requestedBySource = new Dictionary<long, decimal>();
            foreach (var input in request.Lines)
            {
                var source = await EligibleSources(db, scope).SingleOrDefaultAsync(x => x.Uid == input.ProductionBalLotId && x.WorkOrderId == order.Uid, ct)
                    ?? throw new FgException($"Source {input.ProductionBalLotId} is not eligible final production stock for this Work Order.");
                var item = await db.IvStockMasters.SingleAsync(x => x.CompanyCode == scope.CompanyCode && x.ICode == source.ItemCode, ct);
                var factor = await DestinationFactorAsync(db, scope.CompanyCode, item, source.BaseUom, ct);
                var quantity = FinishedGoodReceiptMath.Convert(input.Quantity, source.ConversionFactorToBase, factor);
                requestedBySource[source.Uid] = requestedBySource.GetValueOrDefault(source.Uid) + quantity.BaseQty;
                if (requestedBySource[source.Uid] > source.BaseQty)
                    throw new FgException($"Requested receipt quantity exceeds the current available production balance for source {source.Uid}.");
                var lotNo = item.LotControl ? (input.LotNo ?? source.PhysicalLotNo ?? source.LotNo).Trim() : "";
                if (item.LotControl && string.IsNullOrWhiteSpace(lotNo)) throw new FgException("A destination lot is required.");
                if (lotNo.Length > 50) throw new FgException("Lot number is limited to 50 characters.");
                await ValidateDestinationAsync(db, scope, input.Warehouse.Trim(), input.Location.Trim(), ct);
                var expiryDate = item.LotControl ? input.ExpiryDate?.Date : null;
                if (expiryDate < date.Date) throw new FgException("Expiry cannot precede the receipt date.");
                var detail = new IvTrxBatchDetail { Batch = r.Batch, CompanyCode = scope.CompanyCode, BranchCode = scope.BranchCode!,
                    BatchNo = r.Batch.BatchNo, DocumentRevision = r.DocumentRevision, TrxLineNo = ++lineNo, TrxType = "FG",
                    ProdCode = order.ProductCode, ProdDesc = order.ProductDescription, ICode = item.ICode, IDesc = item.IDesc,
                    ToWarehouse = input.Warehouse.Trim(), ToLocation = input.Location.Trim(), ToLotNo = lotNo, ToStdQty = quantity.DestinationQty,
                    ToStdUom = item.StdUom, IStatus = "ACTIVE", ExpiryDate = expiryDate };
                r.Sources.Add(new() { Detail = detail, DocumentRevision = r.DocumentRevision, ProductionBalLotId = source.Uid, RequestedQty = input.Quantity,
                    SourceUom = source.Uom, DestinationUom = item.StdUom!, BaseUom = source.BaseUom, SourceFactor = source.ConversionFactorToBase,
                    DestinationFactor = factor, BaseQty = quantity.BaseQty });
            }
            await db.SaveChangesAsync(ct);
            if (!await db.ProductionPostingLinks.AnyAsync(x => x.CompanyCode == scope.CompanyCode
                    && x.BranchCode == scope.BranchCode
                    && x.CommandType == ProductionPostingCommandTypes.FinishedGoodReceiptPost
                    && x.InventoryBatchNo == r.Batch.BatchNo && x.DocumentRevision == r.DocumentRevision
                    && x.Status == ProductionPostingLinkStatuses.Draft, ct))
            {
                db.ProductionPostingLinks.Add(new ProductionPostingLink
                {
                    CompanyCode = scope.CompanyCode, BranchCode = scope.BranchCode!, WorkOrderId = r.WorkOrderId,
                    CommandType = ProductionPostingCommandTypes.FinishedGoodReceiptPost,
                    PostingRequestId = Guid.NewGuid().ToString("N"), DocumentRevision = r.DocumentRevision,
                    ProductionDocumentType = ProductionDocumentTypes.FinishedGoodReceipt,
                    ProductionDocumentNo = r.Batch.BatchNo.ToString(CultureInfo.InvariantCulture), InventoryBatchNo = r.Batch.BatchNo,
                    Status = ProductionPostingLinkStatuses.Draft, CreatedDate = clock.Now, CreatedBy = User(scope)
                });
                await db.SaveChangesAsync(ct);
            }
            var committedRevision = r.DocumentRevision;
            var committedRowVersion = r.RowVersion.ToArray();
            var committedDocNo = r.Batch.BatchNo.ToString(CultureInfo.InvariantCulture);
            if (createToken is not null)
            {
                TestHookBeforeQuickCreateIntentInsert?.Invoke();
                db.ProductionQuickEntryCreateIntents.Add(new ProductionQuickEntryCreateIntent
                {
                    CompanyCode = scope.CompanyCode,
                    BranchCode = scope.BranchCode!,
                    DocumentKind = ProductionQuickEntryDocumentKinds.FgReceipt,
                    CreateRequestId = createToken,
                    FingerprintVersion = 1,
                    RequestFingerprint = createFingerprint!,
                    AuthoritativeDocumentId = r.BatchId,
                    AuthoritativeDocumentNo = committedDocNo,
                    OriginalDocumentRevision = committedRevision,
                    OriginalRowVersion = committedRowVersion,
                    BatchActionId = request.QuickEntryActionId,
                    CreatedDate = clock.Now,
                    CreatedBy = User(scope),
                });
                await db.SaveChangesAsync(ct);
            }
            await tx.CommitAsync(ct);
            if (createToken is not null)
                TestHookAfterQuickCreateCommit?.Invoke();

            var mapped = await MapAsync(db, r, ct);
            var changedAfterCommit = !string.Equals(mapped.Status, IvBatchStatuses.New, StringComparison.Ordinal)
                || mapped.Revision != committedRevision
                || !mapped.RowVersion.SequenceEqual(committedRowVersion);
            return IvMasterOperationResult<FinishedGoodReceiptQuickCreateResult>.Ok(new FinishedGoodReceiptQuickCreateResult
            {
                WasReplay = false,
                AuthoritativeDocumentId = r.BatchId,
                AuthoritativeDocumentNo = committedDocNo,
                OriginalDocumentRevision = committedRevision,
                OriginalRowVersion = committedRowVersion,
                CurrentDocument = mapped,
                WasDeletedAfterCommit = false,
                WasChangedAfterCommit = changedAfterCommit,
            });
        }
        catch (FgException e) { return Fail<FinishedGoodReceiptQuickCreateResult>(e.Message, e.Code); }
        catch (DbUpdateConcurrencyException) { return Fail<FinishedGoodReceiptQuickCreateResult>("The receipt changed. Reload before saving.", IvMasterErrorCode.Concurrency); }
        catch (DbUpdateException) when (createToken is not null && resolvedScope is not null)
        {
            await using var reconcileDb = await factory.CreateDbContextAsync(ct);
            var replayIntent = await FindQuickFgIntentAsync(reconcileDb, resolvedScope, createToken, ct);
            if (replayIntent is not null)
                return await BuildQuickFgReplayResultAsync(reconcileDb, resolvedScope, replayIntent, createFingerprint!, ct);
            return Fail<FinishedGoodReceiptQuickCreateResult>(
                "Finished Good Receipt creation conflicted with another request; reconcile with the same CreateRequestId.",
                IvMasterErrorCode.Concurrency);
        }
        catch (InvalidOperationException e) { return Fail<FinishedGoodReceiptQuickCreateResult>(e.Message); }
    }

    private static async Task<decimal> DestinationFactorAsync(AppDbContext db, string company, IvStockMaster item, string baseUom, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(item.StdUom) || string.IsNullOrWhiteSpace(baseUom)) throw new FgException("Item standard/base UOM is missing.");
        if (item.StdUom == baseUom) return 1;
        var conversion = await db.IvItemUomConversions.SingleOrDefaultAsync(x => x.CompanyCode == company && x.ItemCode == item.ICode && x.IsActive
            && ((x.FromUom == item.StdUom && x.ToUom == baseUom) || (x.ToUom == item.StdUom && x.FromUom == baseUom)), ct);
        if (conversion is null || conversion.FromQty <= 0 || conversion.ToQty <= 0) throw new FgException("No approved destination-to-base UOM conversion exists.");
        return decimal.Round(conversion.FromUom == item.StdUom ? conversion.ToQty / conversion.FromQty : conversion.FromQty / conversion.ToQty, 8, MidpointRounding.AwayFromZero);
    }

    private static async Task ValidateDestinationAsync(AppDbContext db, InventoryTenantScope scope, string warehouse, string location, CancellationToken ct)
    {
        var wh = await db.IvWarehouses.AsNoTracking()
            .Where(x => x.CompanyCode == scope.CompanyCode && x.BranchCode == scope.BranchCode && x.WarehouseCode == warehouse && x.IsActive)
            .Select(x => new { x.WarehouseType })
            .FirstOrDefaultAsync(ct);
        if (wh is null)
            throw new FgException("Select an active warehouse in the current branch.");
        if (ErpWeb.Core.Subcon.SubconCustodyGuardService.IsCustodyWarehouseType(wh.WarehouseType))
            throw new FgException(ErpWeb.Core.Subcon.SubconCustodyConstants.DestinationCustodyBlocked);
        if (location.Length > 0 && !await db.IvLocations.AnyAsync(x =>
            x.CompanyCode == scope.CompanyCode && x.BranchCode == scope.BranchCode
            && x.WarehouseCode == warehouse && x.LocCode == location && x.IsActive, ct))
            throw new FgException("Select an active location in the destination warehouse.");
    }

    public async Task<IvMasterOperationResult<bool>> DeleteAsync(int id, byte[] expectedVersion, CancellationToken ct = default)
    {
        try
        {
            var scope = await ScopeAsync(PermissionCodes.Delete, ct);
            await using var db = await factory.CreateDbContextAsync(ct); db.FinishedGoodReceiptWrite = true;
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await branchLock.AcquireAsync(db, scope.CompanyCode, scope.BranchCode!, ct);
            var r = await LoadAsync(db, scope, id, true, ct); Version(r, expectedVersion);
            if (r.DeletedAtUtc is not null || r.Batch.DeletedAtUtc is not null)
            {
                await tx.CommitAsync(ct);
                return IvMasterOperationResult<bool>.Ok(true);
            }

            var decision = await TransactionDeleteApplicator.DecideAsync(
                db,
                new TransactionDeleteSubject(
                    scope.CompanyCode, scope.BranchCode!,
                    TransactionDeleteOwnerTypes.ProductionFinishedGood,
                    r.BatchId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    r.Batch.BatchNo.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                ct);
            if (decision.Mode == TransactionDeleteMode.Block)
                throw new FgException(decision.BlockingReason ?? TransactionDeleteMessages.NotDeletableStatus);
            if (decision.Mode == TransactionDeleteMode.ArchiveHistorical)
            {
                InventoryBatchRetention.Archive(r, scope.UserId, null);
                InventoryBatchRetention.Archive(r.Batch, scope.UserId, null);
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                return IvMasterOperationResult<bool>.Ok(true);
            }

            db.ProductionFinishedGoodSourceRows.RemoveRange(r.Sources); db.IvTrxBatchDetails.RemoveRange(r.Sources.Select(x => x.Detail));
            db.ProductionFinishedGoodReceiptRows.Remove(r); db.IvTrxBatches.Remove(r.Batch);
            await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); return IvMasterOperationResult<bool>.Ok(true);
        }
        catch (FgException e) { return Fail<bool>(e.Message, e.Code); }
        catch (DbUpdateConcurrencyException) { return Fail<bool>("The receipt changed. Reload before deleting.", IvMasterErrorCode.Concurrency); }
    }

}
