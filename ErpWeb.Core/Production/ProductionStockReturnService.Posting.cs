using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Quality;
using ErpWeb.Core.Services;
using ErpWeb.Core.StockLedger;
using ErpWeb.Core.StockLedger.Costing;
using ErpWeb.Core.Transactions;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Production;
using ErpWeb.Model.Entities.StockLedger;
using Microsoft.EntityFrameworkCore;
using ErpWeb.Model.Repositories.Inventory;

namespace ErpWeb.Core.Production;

public sealed partial class ProductionStockReturnService
{
    public Task<IvMasterOperationResult<ProductionStockReturnDocument>> PostAsync(ProductionStockReturnCommand request, CancellationToken ct = default)
        => ExecuteAsync(request, reversal: false, ct);

    public Task<IvMasterOperationResult<ProductionStockReturnDocument>> RollbackAsync(ProductionStockReturnCommand request, CancellationToken ct = default)
        => ExecuteAsync(request, reversal: true, ct);

    private async Task<IvMasterOperationResult<ProductionStockReturnDocument>> ExecuteAsync(
        ProductionStockReturnCommand request, bool reversal, CancellationToken ct)
    {
        string? documentNo = null;
        var action = reversal ? ErpErrorAction.Rollback : ErpErrorAction.Post;
        try
        {
            var scope = await ScopeAsync(reversal ? PermissionCodes.Rollback : PermissionCodes.Post, ct);
            if (request.RequestId == Guid.Empty) throw new ReturnException("A stable request ID is required.");
            if (reversal && (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Trim().Length > 500))
                throw new ReturnException("Enter a rollback reason of at most 500 characters.");
            var commandType = reversal ? ProductionPostingCommandTypes.ProductionStockReturnRollback
                : ProductionPostingCommandTypes.ProductionStockReturnPost;
            var fingerprint = StockPostingFingerprint.Create(
                new { request.Id, Version = Convert.ToBase64String(request.ExpectedVersion), Command = commandType, Reason = request.Reason?.Trim() }, new { });
            await using var db = await factory.CreateDbContextAsync(ct);
            db.ProductionStockReturnWrite = true;
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await branchLock.AcquireAsync(db, scope.CompanyCode, scope.BranchCode!, ct);
            var replay = await db.StockPostings.AsNoTracking().SingleOrDefaultAsync(x => x.CompanyCode == scope.CompanyCode
                && x.BranchCode == scope.BranchCode && x.CommandType == commandType
                && x.RequestId == request.RequestId, ct);
            if (replay is not null)
            {
                if (replay.RequestFingerprint != fingerprint.RequestFingerprint) throw new ReturnException("The request ID was reused with different input.");
                if (replay.SealedAtUtc is null) throw new ReturnException("The existing posting is not sealed; reconciliation is required.");
                var recorded = await LoadAsync(db, scope, request.Id, false, ct);
                var replayResult = await MapAsync(db, recorded, scope, ct);
                return IvMasterOperationResult<ProductionStockReturnDocument>.Ok(replayResult);
            }

            var r = await LoadAsync(db, scope, request.Id, true, ct);
            Version(r, request.ExpectedVersion);
            documentNo = r.Batch.BatchNo.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (r.DeletedAtUtc is not null || r.Batch.DeletedAtUtc is not null)
                throw new ReturnException(TransactionLifecycleGuard.ArchivedError(r.DeletedAtUtc ?? r.Batch.DeletedAtUtc, "This return")!);
            if (r.Batch.TrxType != IvTrxTypes.ProductionStockReturn
                || r.Batch.BatchStatus != (reversal ? IvBatchStatuses.Posted : IvBatchStatuses.New))
                throw new ReturnException(reversal ? "Only a POSTED Production Stock Return can be reversed."
                    : "Only a NEW Production Stock Return can be posted.");
            if (reversal && r.PostingId is not long)
                throw new ReturnException("The original PRTN posting is missing.");
            var originalPostingId = r.PostingId;
            if (reversal && await ProductionPostingGenerationGuard.ValidateRollbackTargetAsync(
                    db, originalPostingId!.Value, scope.CompanyCode, scope.BranchCode!, "PRODUCTION",
                    ProductionDocumentTypes.ProductionStockReturn,
                    r.BatchId.ToString(System.Globalization.CultureInfo.InvariantCulture), r.DocumentRevision, ct)
                is string generationError)
                throw new ReturnException(generationError);
            var postLink = await db.ProductionPostingLinks.SingleOrDefaultAsync(x =>
                x.CompanyCode == scope.CompanyCode && x.BranchCode == scope.BranchCode
                && x.CommandType == ProductionPostingCommandTypes.ProductionStockReturnPost
                && x.InventoryBatchNo == r.Batch.BatchNo && x.DocumentRevision == r.DocumentRevision
                && x.Status == (reversal ? ProductionPostingLinkStatuses.Succeeded : ProductionPostingLinkStatuses.Draft), ct);
            if (postLink is null && !reversal)
            {
                postLink = new ProductionPostingLink
                {
                    CompanyCode = scope.CompanyCode, BranchCode = scope.BranchCode!, WorkOrderId = r.WorkOrderId,
                    CommandType = ProductionPostingCommandTypes.ProductionStockReturnPost,
                    PostingRequestId = Guid.NewGuid().ToString("N"), DocumentRevision = r.DocumentRevision,
                    ProductionDocumentType = ProductionDocumentTypes.ProductionStockReturn,
                    ProductionDocumentNo = r.Batch.BatchNo.ToString(), InventoryBatchNo = r.Batch.BatchNo,
                    SnapshotRevision = r.SnapshotRevision, SnapshotHash = r.SnapshotHash,
                    Status = ProductionPostingLinkStatuses.Draft, CreatedDate = clock.Now, CreatedBy = User(scope)
                };
                db.ProductionPostingLinks.Add(postLink);
                await db.SaveChangesAsync(ct);
            }
            if (postLink is null)
                throw new ReturnException("The current Production Stock Return posting generation link is missing.");
            var date = reversal ? clock.Now : r.Batch.TrxDtTime;
            if (TransactionPostingDateGuard.FutureDateError(date, clock.Today) is string futureDateError)
                throw new ReturnException(futureDateError);
            if (r.Lines.Count == 0) throw new ReturnException("The return has no lines.");

            var order = await LockWorkOrderAsync(db, scope.CompanyCode, scope.BranchCode!, r.WorkOrderId, ct);
            if (!reversal && WorkOrderError(order, r.SnapshotRevision, r.SnapshotHash) is { } snapshotError)
                throw new ReturnException(snapshotError, IvMasterErrorCode.Concurrency);
            var pools = new Dictionary<long, ProductionBalLot>();
            var authorities = new Dictionary<long, SourceAuthority>();
            foreach (var sourceId in r.Lines.Select(x => x.ProductionBalLotId).Distinct().Order())
            {
                var pool = db.Database.IsSqlServer()
                    ? await db.ProductionBalLots.FromSqlInterpolated($"SELECT * FROM dbo.PrProductionBalLot WITH (UPDLOCK,HOLDLOCK) WHERE UID={sourceId}").SingleAsync(ct)
                    : await db.ProductionBalLots.SingleAsync(x => x.Uid == sourceId, ct);
                if (pool.WorkOrderId != r.WorkOrderId || pool.CompanyCode != scope.CompanyCode || pool.BranchCode != scope.BranchCode)
                    throw new ReturnException("Return source tenant or Work Order identity changed.");
                pools.Add(sourceId, pool);
                var authority = await RequireSourceAsync(db, scope, pool, ct, date, forRollback: reversal);
                authorities.Add(sourceId, authority);
                if (!reversal)
                {
                    if (pool.LastStockEventEffectiveAt > date || pool.LastMovementDate > date)
                        throw new ReturnException($"Return date precedes a Production stock event for pool {pool.Uid}.");
                }
            }

            if (reversal)
            {
                var preOriginalPosting = await db.StockPostings.AsNoTracking().SingleAsync(x => x.Id == originalPostingId!.Value, ct);
                var prePoolIds = pools.Keys.ToArray();
                var hasLaterPoolMovement = await (from m in db.ProductionBalLotMovements
                    join p in db.StockPostings on m.StockPostingId equals p.Id
                    where prePoolIds.Contains(m.ProductionBalLotId) && p.PostingSequence > preOriginalPosting.PostingSequence
                        && p.SealedAtUtc != null && m.OriginalMovementId == null
                        && !db.StockPostings.Any(x => x.ReversesPostingId == p.Id && x.SealedAtUtc != null)
                    select m.Uid).AnyAsync(ct);
                if (hasLaterPoolMovement)
                    throw new ReturnException("Reverse later active Production pool movements first.", IvMasterErrorCode.InUse);
                var preFactMovementIds = await db.ProductionStockReturnFacts.AsNoTracking()
                    .Where(x => x.BatchId == r.BatchId && x.StockPostingId == originalPostingId!.Value && x.ReversesFactId == null)
                    .Select(x => x.ProductionMovementId)
                    .ToArrayAsync(ct);
                if (preFactMovementIds.Length > 0
                    && await ProductionPoolValuationService.HasActiveDependentsAsync(db, preFactMovementIds, ct))
                    throw new ReturnException("Reverse later active Production movements that depend on this return first.", IvMasterErrorCode.InUse);
            }

            var exactReturnValue = 0m;
            var destinationBalanceId = 0;
            if (r.Lines.Count == 1)
            {
                var singleLine = r.Lines.Single();
                var singlePool = pools[singleLine.ProductionBalLotId];
                destinationBalanceId = authorities[singleLine.ProductionBalLotId].InventoryBalance.Id;
                if (!reversal && singlePool.BaseQty > 0m && singleLine.BaseQty <= singlePool.BaseQty)
                    exactReturnValue = FinishedGoodReceiptMath.AllocateValue(
                        singlePool.BaseQty, singlePool.TotalCost, [(singleLine.Id, singleLine.BaseQty)])[singleLine.Id];
            }
            var replayPrep = await inventoryPosting.PrepareProductionStockReturnReplayInTransactionAsync(
                db, scope.CompanyCode, scope.BranchCode!, r.Batch.BatchNo, r.DocumentRevision,
                reversal, exactReturnValue, destinationBalanceId, reversal ? originalPostingId : null, ct);
            if (replayPrep.Error is not null)
                throw new ReturnException(replayPrep.Error);
            var replayPlan = replayPrep.Plan;
            if (reversal && replayPrep.OriginalEffectiveAt is DateTime originalEffectiveAt)
                date = originalEffectiveAt;

            var snapshot = StockPostingFingerprint.Create(
                new { request.Id, Version = Convert.ToBase64String(request.ExpectedVersion), Command = commandType, Reason = request.Reason?.Trim() },
                new
                {
                    r.BatchId, r.WorkOrderId, r.DocumentRevision, r.SnapshotRevision, r.SnapshotHash,
                    EffectiveAt = date,
                    Lines = r.Lines.OrderBy(x => x.Id).Select(x => new
                    {
                        x.Id, x.ProductionBalLotId, x.SourceIssueMovementId, x.RequestedQty, x.BaseQty,
                        x.SourceUom, x.BaseUom, x.SourceFactor,
                        SourceBalanceId = authorities[x.ProductionBalLotId].InventoryBalance.Id,
                        SourceWarehouse = authorities[x.ProductionBalLotId].InventoryBalance.WhCode,
                        SourceLocation = authorities[x.ProductionBalLotId].InventoryBalance.LocCode,
                        SourceLotNo = authorities[x.ProductionBalLotId].InventoryBalance.LotNo,
                        SourceStatus = authorities[x.ProductionBalLotId].InventoryBalance.IStatus,
                        SourceStdUom = authorities[x.ProductionBalLotId].InventoryBalance.StdUom
                    })
                });
            var postingCommand = new StockPostingCommand
            {
                RequestId = request.RequestId, CommandType = commandType, SourceModule = "PRODUCTION",
                SourceDocumentType = ProductionDocumentTypes.ProductionStockReturn,
                SourceDocumentId = r.BatchId.ToString(), SourceDocumentNo = r.Batch.BatchNo.ToString(),
                DocumentRevision = r.DocumentRevision, PostingRole = reversal ? "REVERSAL" : "PRIMARY",
                EffectiveAt = date, Evidence = snapshot, ReversesPostingId = reversal ? originalPostingId : null,
                ReasonText = reversal ? request.Reason!.Trim() : null
            };
            var begin = await coordinator.BeginInTransactionAsync(db, postingCommand, ct);
            if (begin.Error is not null)
                throw new ReturnException(begin.Error.Message, IvMasterErrorCode.Validation,
                    ProductionOperatorErrorLog.Ledger(logger, null, begin.Error, ErpDocumentKind.ProductionStockReturn,
                        documentNo, action, "Production Stock Return begin"));
            if (!begin.LedgerEnabled || begin.Context is null)
                throw new ReturnException("An active V2 stock ledger is required. No legacy Production Stock Return is permitted.");
            var context = begin.Context;
            await using var postingScope = new StockPostingAbortScope(coordinator, context);
            ProductionPostingLink link;
            if (reversal)
            {
                link = new ProductionPostingLink
                {
                    CompanyCode = scope.CompanyCode, BranchCode = scope.BranchCode!, WorkOrderId = r.WorkOrderId,
                    CommandType = commandType, PostingRequestId = request.RequestId.ToString("N"),
                    DocumentRevision = r.DocumentRevision,
                    ProductionDocumentType = ProductionDocumentTypes.ProductionStockReturn,
                    ProductionDocumentNo = r.Batch.BatchNo.ToString(), InventoryBatchNo = r.Batch.BatchNo,
                    SnapshotRevision = r.SnapshotRevision, SnapshotHash = r.SnapshotHash,
                    OriginalPostingLinkId = postLink.Uid, CreatedDate = date, CreatedBy = User(scope),
                    Status = ProductionPostingLinkStatuses.Pending
                };
                db.ProductionPostingLinks.Add(link);
                await db.SaveChangesAsync(ct);
            }
            else
            {
                link = postLink;
                link.Status = ProductionPostingLinkStatuses.Pending;
            }
            context.Posting.ProductionPostingLinkId = link.Uid;
            await stock.LockStockMastersAsync(db, scope.CompanyCode, pools.Values.Select(x => x.ItemCode).Distinct().Order(StringComparer.Ordinal), ct);
            IvInventoryPostingBatchResult? replayInvResult;
            if (reversal) replayInvResult = await ReverseLegsAsync(context, r, pools, authorities, link, scope, request.Reason!.Trim(), replayPlan, ct);
            else replayInvResult = await PostLegsAsync(context, r, pools, authorities, link, scope, replayPlan, ct);

            link.Status = ProductionPostingLinkStatuses.Succeeded; link.CompletedDate = date;
            if (reversal)
            {
                r.ReversalPostingId = context.Posting.Id; r.ReversalReason = request.Reason!.Trim();
                r.DocumentRevision = checked(r.DocumentRevision + 1);
                r.Batch.BatchStatus = IvBatchStatuses.New; r.Batch.RollbackDate = date; r.Batch.RollbackBy = User(scope);
                r.Batch.RollbackCount++; r.Batch.RollbackOperationId = request.RequestId;
                short lineNo = 0;
                foreach (var source in r.Lines.OrderBy(x => x.Id).ToArray())
                {
                    var sourceDetail = source.Detail;
                    var detail = new IvTrxBatchDetail
                    {
                        Batch = r.Batch, BatchId = r.BatchId, CompanyCode = r.CompanyCode, BranchCode = r.BranchCode,
                        BatchNo = r.Batch.BatchNo, DocumentRevision = r.DocumentRevision, TrxLineNo = ++lineNo,
                        TrxType = IvTrxTypes.ProductionStockReturn, ProdCode = sourceDetail.ProdCode, ProdDesc = sourceDetail.ProdDesc,
                        ICode = sourceDetail.ICode, IDesc = sourceDetail.IDesc, ToWarehouse = sourceDetail.ToWarehouse,
                        ToLocation = sourceDetail.ToLocation, ToLotNo = sourceDetail.ToLotNo, ToStdQty = source.BaseQty,
                        ToStdUom = source.BaseUom, ToPurQty = source.RequestedQty, ToPurUom = source.SourceUom,
                        IStatus = sourceDetail.IStatus, IClassCode = sourceDetail.IClassCode, ExpiryDate = sourceDetail.ExpiryDate,
                        Reason = sourceDetail.Reason, Remarks = sourceDetail.Remarks, LocationCode = sourceDetail.LocationCode
                    };
                    r.Lines.Add(new ProductionStockReturnLine
                    {
                        Return = r, BatchId = r.BatchId, Detail = detail, DocumentRevision = r.DocumentRevision,
                        ProductionBalLotId = source.ProductionBalLotId, SourceIssueMovementId = source.SourceIssueMovementId,
                        RequestedQty = source.RequestedQty, SourceUom = source.SourceUom, BaseUom = source.BaseUom,
                        SourceFactor = source.SourceFactor, BaseQty = source.BaseQty
                    });
                }
                db.ProductionPostingLinks.Add(new ProductionPostingLink
                {
                    CompanyCode = scope.CompanyCode, BranchCode = scope.BranchCode!, WorkOrderId = r.WorkOrderId,
                    CommandType = ProductionPostingCommandTypes.ProductionStockReturnPost,
                    PostingRequestId = Guid.NewGuid().ToString("N"), DocumentRevision = r.DocumentRevision,
                    ProductionDocumentType = ProductionDocumentTypes.ProductionStockReturn,
                    ProductionDocumentNo = r.Batch.BatchNo.ToString(), InventoryBatchNo = r.Batch.BatchNo,
                    SnapshotRevision = r.SnapshotRevision, SnapshotHash = r.SnapshotHash,
                    Status = ProductionPostingLinkStatuses.Draft, CreatedDate = date, CreatedBy = User(scope)
                });
            }
            else
            {
                r.PostingId = context.Posting.Id; r.Batch.BatchStatus = IvBatchStatuses.Posted;
                r.ReversalPostingId = null; r.ReversalReason = null;
                r.Batch.PostedDate = date; r.Batch.PostedBy = User(scope); r.Batch.PostedCount++;
                r.Batch.PostingOperationId = request.RequestId;
            }
            await db.SaveChangesAsync(ct);
            if (replayPlan is not null)
                await inventoryPosting.CompleteStockInInTransactionAsync(context, replayInvResult!, ct);
            else
                await coordinator.CompleteInTransactionAsync(context, ct);
            postingScope.MarkCompleted();
            if (context.Posting.SealedAtUtc is null) throw new ProductionPostingInvariantException("The PRTN posting was not sealed.");
            await tx.CommitAsync(ct);
            return IvMasterOperationResult<ProductionStockReturnDocument>.Ok(await MapAsync(db, r, scope, ct));
        }
        catch (ReturnException e) { return Fail<ProductionStockReturnDocument>(e.Message, e.Code, e.OperatorError); }
        catch (StockLedgerException e)
        {
            return Fail<ProductionStockReturnDocument>(e.Error.Message, IvMasterErrorCode.Validation,
                ProductionOperatorErrorLog.Ledger(logger, e, e.Error, ErpDocumentKind.ProductionStockReturn,
                    documentNo, action, "Production Stock Return"));
        }
        catch (DbUpdateConcurrencyException) { return Fail<ProductionStockReturnDocument>("Stock or return document changed. Reload and retry.", IvMasterErrorCode.Concurrency); }
        catch (InvalidOperationException e) { return Fail<ProductionStockReturnDocument>(e.Message); }
    }

    private async Task<IvInventoryPostingBatchResult?> PostLegsAsync(StockPostingContext context, ProductionStockReturn r,
        IReadOnlyDictionary<long, ProductionBalLot> pools, IReadOnlyDictionary<long, SourceAuthority> authorities,
        ProductionPostingLink link, InventoryTenantScope scope, ProductionStockReturnReplayPlan? replayPlan, CancellationToken ct)
    {
        var db = context.Db;
        var values = new Dictionary<long, decimal>();
        foreach (var group in r.Lines.GroupBy(x => x.ProductionBalLotId))
        {
            var pool = pools[group.Key];
            foreach (var pair in FinishedGoodReceiptMath.AllocateValue(pool.BaseQty, pool.TotalCost,
                         group.Select(x => (x.Id, x.BaseQty)).ToArray()))
                values.Add(pair.Key, pair.Value);
        }
        foreach (var line in r.Lines.OrderBy(x => x.Id))
        {
            var pool = pools[line.ProductionBalLotId];
            var source = authorities[pool.Uid];
            if (pool.LastStockEventEffectiveAt > context.Posting.EffectiveAt || pool.LastMovementDate > context.Posting.EffectiveAt)
                throw new ReturnException($"Return date precedes a Production stock event for pool {pool.Uid}.");
            if (line.SourceIssueMovementId != source.Issue.Uid || line.SourceFactor != pool.ConversionFactorToBase
                || line.SourceUom != pool.Uom || line.BaseUom != pool.BaseUom
                || IvQty.Round(line.RequestedQty * line.SourceFactor) != line.BaseQty
                || IvQty.Round(line.BaseQty / line.SourceFactor) != line.RequestedQty
                || line.BaseQty > pool.BaseQty || line.BaseQty > source.Contribution.Contribution.AvailableBaseQty)
                throw new ReturnException($"Return source or quantity changed for Production pool {pool.Uid}; save the draft again.");
        }

        var snapshots = new Dictionary<int, (decimal? UnitPrice, decimal? Cost, string? PriceEvidence)>();
        foreach (var id in authorities.Values.Select(x => x.InventoryBalance.Id).Distinct().Order())
        {
            var tracked = await db.IvBalLocs.SingleAsync(x => x.Id == id && x.CompanyCode == scope.CompanyCode && x.BranchCode == scope.BranchCode, ct);
            if (tracked.Id != id) throw new ReturnException("The exact original Inventory source identity changed.");
            snapshots.Add(id, (tracked.UnitPrice, tracked.Cost, tracked.PriceEvidence));
        }
        foreach (var line in r.Lines)
        {
            var pool = pools[line.ProductionBalLotId];
            line.Detail.UnitPrice = IvQty.Round(values[line.Id] / line.BaseQty);
            line.Detail.Cost = line.Detail.UnitPrice; line.Detail.CostPrice = line.Detail.UnitPrice;
            line.Detail.BaseUnitPrices = line.Detail.UnitPrice; line.Detail.PriceEvidence = "PRTN_EXACT_BASE_CURRENCY";
            line.Detail.ToWarehouse = authorities[pool.Uid].IssueHistory.FrWarehouse;
            line.Detail.ToLocation = authorities[pool.Uid].IssueHistory.FrLocation;
            line.Detail.ToLotNo = authorities[pool.Uid].IssueHistory.FrLotNo ?? "";
            line.Detail.ToStdQty = line.BaseQty; line.Detail.ToStdUom = line.BaseUom;
            line.Detail.IStatus = authorities[pool.Uid].IssueHistory.IStatus;
            line.Detail.ExpiryDate = authorities[pool.Uid].IssueHistory.FromLotId is int lotId
                ? await db.IvLots.Where(x => x.Id == lotId).Select(x => x.ExpiryDate).SingleAsync(ct) : null;
        }

        IvInventoryPostingBatchResult? replayInvResult = null;
        IvTrxHistory[] histories;
        if (replayPlan is not null)
        {
            var replay = await inventoryPosting.PostProductionStockReturnReplayInTransactionAsync(
                context, db, scope.CompanyCode, scope.BranchCode!, User(scope), r.Batch.BatchNo, replayPlan, ct);
            if (!replay.Result.Succeeded || replay.History is null)
                throw new ReturnException(replay.Result.ErrorMessage ?? "Inventory stock-in replay rejected the Production Stock Return.");
            replayInvResult = replay.Result;
            histories = [replay.History];
        }
        else
        {
            var inventory = await inventoryPosting.PostStockInInTransactionAsync(context, db, scope.CompanyCode,
                scope.BranchCode!, User(scope), r.Batch.BatchNo, IvTrxTypes.ProductionStockReturn, ct);
            if (!inventory.Succeeded) throw new ReturnException(inventory.ErrorMessage ?? "Inventory stock-in core rejected the Production Stock Return.");
            histories = db.ChangeTracker.Entries<IvTrxHistory>().Where(x => x.State == EntityState.Added
                    && x.Entity.StockPostingId == context.Posting.Id && x.Entity.TrxType == IvTrxTypes.ProductionStockReturn)
                .Select(x => x.Entity).OrderBy(x => x.TrxLineNo).ToArray();
            if (histories.Length != r.Lines.Count) throw new ReturnException("Inventory stock-in core did not create one history row per return line.");
            await db.SaveChangesAsync(ct);
        }
        var historyByLine = histories.ToDictionary(x => x.TrxLineNo);
        foreach (var line in r.Lines)
        {
            var history = historyByLine[line.Detail.TrxLineNo];
            var source = authorities[line.ProductionBalLotId];
            if (line.Detail.ToBalLocId != source.InventoryBalance.Id
                || (source.Item.LotControl && line.Detail.ToLotId != source.InventoryBalance.LotId))
                throw new ReturnException("The Inventory stock-in core resolved a different destination than the exact original ISSUE balance.");
            history.ExactTransferredValue = values[line.Id]; history.EvidenceBaseQty = line.BaseQty;
            history.EvidenceBaseUom = line.BaseUom; history.PriceEvidence = "PRTN_EXACT_BASE_CURRENCY";
            line.Detail.ToBalLocId = history.ToBalLocId; line.Detail.ToLotId = history.ToLotId;
        }
        await db.SaveChangesAsync(ct);
        foreach (var group in r.Lines.GroupBy(x => authorities[x.ProductionBalLotId].InventoryBalance.Id))
        {
            var balance = await db.IvBalLocs.SingleAsync(x => x.Id == group.Key, ct);
            var before = snapshots[group.Key];
            db.ProductionStockReturnPriceSnapshots.Add(new ProductionStockReturnPriceSnapshot
            {
                StockPostingId = context.Posting.Id, DestinationBalanceId = group.Key,
                PreviousUnitPrice = before.UnitPrice, PreviousCost = before.Cost, PreviousPriceEvidence = before.PriceEvidence,
                PostedUnitPrice = balance.UnitPrice, PostedCost = balance.Cost, PostedPriceEvidence = balance.PriceEvidence
            });
        }
        if (replayPlan is null)
            await inventoryPosting.ValuePostingInTransactionAsync(context, ct);
        var valuationFacts = await db.StockValuationFacts.Where(x => x.StockPostingId == context.Posting.Id
            && x.Direction > 0 && x.MovementCode == "PRODUCTION_STOCK_RETURN_IN").ToListAsync(ct);
        var legs = new List<ProductionStockLeg>();
        foreach (var line in r.Lines.OrderBy(x => x.Id))
        {
            var pool = pools[line.ProductionBalLotId]; var source = authorities[pool.Uid];
            var history = historyByLine[line.Detail.TrxLineNo];
            var stockValue = StockLedgerPrecision.Money(valuationFacts.Where(x => x.InventoryHistoryId == history.Id).Sum(x => x.CostAmount));
            if (!valuationFacts.Any(x => x.InventoryHistoryId == history.Id)
                || (context.CostMethod != StockCostMethods.Standard && stockValue != values[line.Id]))
                throw new ReturnException("Inventory valuation does not reconcile to the exact Production return value.");
            var leg = new ProductionStockLeg(pool, ProductionBalLotMovementTypes.Return, line.RequestedQty, line.BaseQty,
                r.WorkOrderId, pool.WorkOrderMaterialId, source.Material.WorkOrderOperationId, null, link.Uid,
                ProductionDocumentTypes.ProductionStockReturn, r.Batch.BatchNo.ToString(), line.Id.ToString(), 0,
                InventoryHistoryId: history.Id, ExactTotalValue: values[line.Id], ValuationStatus: ProductionPoolValuationService.Verified);
            legs.Add(leg);
        }
        var movements = await production.ApplyAsync(context, legs, ct);
        await db.SaveChangesAsync(ct);
        var directives = new ProductionPoolValuationDirectives
        {
            RequiredReceiptMovementByOutboundMovementId = movements.ToDictionary(x => x.Uid,
                x => authorities.Values.Single(a => a.Pool.Uid == x.ProductionBalLotId).IssueBalanceMovement.Uid)
        };
        await ProductionPoolValuationService.RecordAsync(context, movements, directives, ct);
        var balanceMovements = movements.ToDictionary(x => x.SourceLineId!, x => x);
        var materialRows = new List<(ProductionStockReturnLine Line, ProductionBalLotMovement Movement,
            IvTrxHistory History, ProductionMaterialMovement Material)>();
        foreach (var line in r.Lines)
        {
            var source = authorities[line.ProductionBalLotId];
            var movement = balanceMovements[line.Id.ToString()];
            var history = historyByLine[line.Detail.TrxLineNo];
            var materialMovement = new ProductionMaterialMovement
            {
                CompanyCode = scope.CompanyCode, BranchCode = scope.BranchCode!, WorkOrderId = r.WorkOrderId,
                WorkOrderMaterialId = source.Material.Uid, WorkOrderOperationId = source.Material.WorkOrderOperationId!.Value,
                MovementType = ProductionMaterialMovementTypes.Return, MovementDate = context.Posting.EffectiveAt,
                ItemCode = movement.ItemCode ?? source.Material.ComponentCode, Qty = line.RequestedQty, Uom = line.SourceUom, BaseQty = line.BaseQty,
                BaseUom = line.BaseUom, ConversionFactorToBase = line.SourceFactor,
                WarehouseCode = source.IssueHistory.FrWarehouse ?? "", LocationCode = source.IssueHistory.FrLocation ?? "",
                LotNo = source.IssueHistory.FrLotNo ?? "", LotId = source.IssueHistory.FromLotId,
                FromBalLocId = source.InventoryBalance.Id, ItemStatus = source.IssueHistory.IStatus ?? "",
                InventoryBatchId = r.BatchId, InventoryBatchNo = r.Batch.BatchNo, InventoryBatchDetailId = line.DetailId,
                InventoryTrxLineNo = line.Detail.TrxLineNo, InventoryHistoryId = history.Id,
                InventoryPostingOperationId = context.Posting.RequestId.ToString("N"),
                ProductionBalLotId = poolUid(line), ProductionBalLotMovementId = movement.Uid,
                UnitCost = movement.UnitCost, TotalCost = movement.TotalCost, PostingLinkId = link.Uid,
                StockPostingId = context.Posting.Id, SourceLineId = line.Id.ToString(), SplitOrdinal = 0,
                OriginalMovementId = source.Issue.Uid, SourceIssueMovementId = source.Issue.Uid,
                Reason = line.Detail.Reason, Remarks = line.Detail.Remarks, CreatedDate = context.Posting.PostedAtUtc, CreatedBy = User(scope)
            };
            db.ProductionMaterialMovements.Add(materialMovement);
            materialRows.Add((line, movement, history, materialMovement));
        }
        await db.SaveChangesAsync(ct);
        foreach (var row in materialRows)
        {
            var line = row.Line; var movement = row.Movement; var history = row.History;
            var source = authorities[line.ProductionBalLotId];
            db.ProductionStockReturnFacts.Add(new ProductionStockReturnFact
            {
                BatchId = r.BatchId, ReturnLineId = line.Id, StockPostingId = context.Posting.Id,
                ProductionMovementId = movement.Uid, ProductionMaterialMovementId = row.Material.Uid,
                InventoryHistoryId = history.Id, DestinationBalanceId = source.InventoryBalance.Id,
                SourceIssueMovementId = source.Issue.Uid, BaseQty = line.BaseQty, TotalValue = values[line.Id]
            });
        }
        await db.SaveChangesAsync(ct);
        await AssertForwardInvariantsAsync(context, r, values, ct);
        return replayInvResult;

        long poolUid(ProductionStockReturnLine line) => line.ProductionBalLotId;
    }

    private async Task AssertForwardInvariantsAsync(StockPostingContext context, ProductionStockReturn r,
        IReadOnlyDictionary<long, decimal> values, CancellationToken ct)
    {
        var db = context.Db;
        foreach (var line in r.Lines)
        {
            var fact = await db.ProductionStockReturnFacts.SingleAsync(x => x.BatchId == r.BatchId
                && x.ReturnLineId == line.Id && x.StockPostingId == context.Posting.Id && x.ReversesFactId == null, ct);
            var movement = await db.ProductionBalLotMovements.SingleAsync(x => x.Uid == fact.ProductionMovementId, ct);
            var material = await db.ProductionMaterialMovements.SingleAsync(x => x.Uid == fact.ProductionMaterialMovementId, ct);
            var history = await db.IvTrxHistories.SingleAsync(x => x.Id == fact.InventoryHistoryId, ct);
            var pool = await db.ProductionBalLots.SingleAsync(x => x.Uid == line.ProductionBalLotId, ct);
            var valuation = await db.ProductionPoolValuationRows.SingleAsync(x => x.ProductionBalLotId == pool.Uid, ct);
            var inventoryValue = await db.StockValuationFacts.Where(x => x.InventoryHistoryId == history.Id
                && x.StockPostingId == context.Posting.Id && x.Direction > 0 && x.MovementCode == "PRODUCTION_STOCK_RETURN_IN")
                .SumAsync(x => (decimal?)x.CostAmount, ct) ?? 0m;
            if (movement.MovementType != ProductionBalLotMovementTypes.Return || movement.OriginalMovementId is not null
                || movement.BaseQty != line.BaseQty || material.MovementType != ProductionMaterialMovementTypes.Return
                || material.OriginalMovementId != line.SourceIssueMovementId || material.SourceIssueMovementId != line.SourceIssueMovementId
                || material.ProductionBalLotMovementId != movement.Uid || history.ExactTransferredValue != values[line.Id]
                || history.EvidenceBaseQty != line.BaseQty || history.ValuationStatus != StockValuationStatuses.Valued
                || fact.TotalValue != values[line.Id] || fact.TotalValue != movement.TotalCost || fact.TotalValue != material.TotalCost
                || valuation.TrackedBaseQty != pool.BaseQty || valuation.TrackedValue != pool.TotalCost
                || (context.CostMethod != StockCostMethods.Standard && StockLedgerPrecision.Money(inventoryValue) != fact.TotalValue))
                throw new ProductionPostingInvariantException($"Return line {line.Id} failed cross-ledger quantity/value lineage.");
        }
    }

    private async Task<IvInventoryPostingBatchResult?> ReverseLegsAsync(StockPostingContext context, ProductionStockReturn r,
        IReadOnlyDictionary<long, ProductionBalLot> pools, IReadOnlyDictionary<long, SourceAuthority> authorities,
        ProductionPostingLink link, InventoryTenantScope scope, string reason,
        ProductionStockReturnReplayPlan? replayPlan, CancellationToken ct)
    {
        var db = context.Db;
        var facts = await db.ProductionStockReturnFacts.Where(x => x.BatchId == r.BatchId
            && x.StockPostingId == r.PostingId && x.ReversesFactId == null).OrderBy(x => x.ReturnLineId).ToListAsync(ct);
        if (facts.Count != r.Lines.Count) throw new ReturnException("The original PRTN cross-ledger facts are incomplete.");
        var effectiveCosts = await ProductionReplayEffectiveCostReader.ReadAsync(db,
            scope.CompanyCode, scope.BranchCode!, facts.Select(x => x.ProductionMovementId).ToArray(), ct);
        var originalPosting = await db.StockPostings.SingleAsync(x => x.Id == r.PostingId, ct);
        var poolIds = pools.Keys.ToArray();
        var laterMovement = await (from m in db.ProductionBalLotMovements
            join p in db.StockPostings on m.StockPostingId equals p.Id
            where poolIds.Contains(m.ProductionBalLotId) && p.PostingSequence > originalPosting.PostingSequence
                && p.SealedAtUtc != null && m.OriginalMovementId == null
                && !db.StockPostings.Any(x => x.ReversesPostingId == p.Id && x.SealedAtUtc != null)
            select m.Uid).AnyAsync(ct);
        if (laterMovement) throw new ReturnException("Reverse later active Production pool movements first.", IvMasterErrorCode.InUse);
        if (await ProductionPoolValuationService.HasActiveDependentsAsync(db,
                facts.Select(x => x.ProductionMovementId).ToArray(), ct))
            throw new ReturnException("Reverse later active Production movements that depend on this return first.", IvMasterErrorCode.InUse);
        var histories = await db.IvTrxHistories.Where(x => facts.Select(f => f.InventoryHistoryId).Contains(x.Id)).ToListAsync(ct);
        if (histories.Count != facts.Count || histories.Any(x => x.ReversesHistoryId is not null
            || x.LedgerVersion != 2 || x.StockPostingId != r.PostingId
            || db.IvTrxHistories.Any(y => y.ReversesHistoryId == x.Id)))
            throw new ReturnException("The original PRTN Inventory history is missing or already reversed.");
        var activeValuations = await StockReplayValuationGenerationResolver.ResolveAsync(db,
            scope.CompanyCode, scope.BranchCode!, histories, ct);
        var historyIds = facts.Select(f => f.InventoryHistoryId).ToArray();
        var originalValuationRows = await db.StockValuationFacts.AsNoTracking()
            .Where(x => x.InventoryHistoryId.HasValue
                && historyIds.Contains(x.InventoryHistoryId.Value)
                && x.StockPostingId == r.PostingId && x.ReversesValuationFactId == null)
            .ToArrayAsync(ct);
        var originalValuationIds = originalValuationRows.Select(x => x.Id).ToArray();
        var valueOnlyAdjustments = await db.StockValuationFacts.AsNoTracking()
            .Where(x => x.InventoryHistoryId == null && x.OriginalValuationFactId.HasValue
                && originalValuationIds.Contains(x.OriginalValuationFactId.Value))
            .ToArrayAsync(ct);
        var costMethod = await new StockCostMethodResolver().ResolveAsync(
            db, scope.CompanyCode, scope.BranchCode!, originalPosting.EffectiveAt, ct);
        if (valueOnlyAdjustments.Any(x =>
                costMethod != StockCostMethods.Fifo
                || x.MovementCode != "PRODUCTION_RETURN_VALUE"
                || x.ValuationSource != "FIFO_PRODUCTION_RETURN_REPLAY"))
            throw new ReturnException("The posted return has unreversed value-only Inventory adjustments and requires replay-aware rollback.",
                IvMasterErrorCode.InUse);
        var valueAdjustmentByHistory = originalValuationRows.ToDictionary(
            orig => orig.InventoryHistoryId!.Value,
            orig => StockLedgerPrecision.Money(valueOnlyAdjustments
                .Where(x => x.OriginalValuationFactId == orig.Id)
                .Sum(x => x.SignedValue)));
        foreach (var fact in facts)
        {
            var effective = effectiveCosts[fact.ProductionMovementId];
            var activeInvFacts = activeValuations[fact.InventoryHistoryId];
            var activeInvTotal = StockLedgerPrecision.Money(
                activeInvFacts.Sum(x => x.CostAmount)
                + valueAdjustmentByHistory.GetValueOrDefault(fact.InventoryHistoryId));
            if (activeInvFacts.Count != 1
                || activeInvFacts[0].Direction != 1
                || activeInvFacts[0].MovementCode != "PRODUCTION_STOCK_RETURN_IN"
                || (costMethod != StockCostMethods.Standard && activeInvTotal != effective.TotalCost))
                throw new ReturnException("The posted return Inventory and Production effective costs do not reconcile for rollback.",
                    IvMasterErrorCode.InUse);
        }
        IvInventoryPostingBatchResult? replayInvResult = null;
        IReadOnlyList<IvTrxHistory> reversedHistories;
        if (replayPlan is not null)
        {
            var replay = await inventoryPosting.RollBackProductionStockReturnReplayInTransactionAsync(
                context, db, scope.CompanyCode, scope.BranchCode!, User(scope), r.Batch.BatchNo, replayPlan, ct);
            if (!replay.Result.Succeeded || replay.ReversalHistory is null)
                throw new ReturnException(replay.Result.ErrorMessage ?? "Inventory stock-in rollback replay rejected the Production Stock Return.");
            replayInvResult = replay.Result;
            reversedHistories = [replay.ReversalHistory];
        }
        else
        {
            var snapshots = await db.ProductionStockReturnPriceSnapshots.Where(x => x.StockPostingId == r.PostingId).ToListAsync(ct);
            if (snapshots.Count == 0) throw new ReturnException("The original PRTN operational price snapshots are missing.");
            foreach (var group in facts.GroupBy(x => x.DestinationBalanceId).OrderBy(x => x.Key))
            {
                var line = r.Lines.Single(x => group.Any(f => f.ReturnLineId == x.Id));
                var source = authorities[line.ProductionBalLotId];
                var slice = IvStockSliceKey.Create(scope.CompanyCode, scope.BranchCode!, source.InventoryBalance.ICode,
                    source.InventoryBalance.WhCode, source.InventoryBalance.LocCode, source.InventoryBalance.LotNo, source.InventoryBalance.IStatus);
                var locked = await stock.LockBalanceSlicesAsync(db, [slice], ct);
                if (!locked.TryGetValue(slice, out var balance) || balance.Id != group.Key)
                    throw new ReturnException("The exact PRTN destination Inventory balance is missing.");
                var snapshot = snapshots.SingleOrDefault(x => x.DestinationBalanceId == balance.Id)
                    ?? throw new ReturnException("The original PRTN destination price snapshot is missing.");
                var overlappingReplayPostingIds = await db.StockReplayRuns.AsNoTracking()
                    .Where(run => run.CompanyCode == scope.CompanyCode
                        && run.BranchCode == scope.BranchCode
                        && run.EarliestEffectiveAt <= originalPosting.EffectiveAt
                        && run.LatestEffectiveAt >= originalPosting.EffectiveAt
                        && db.StockPostings.Any(p => p.Id == run.RootStockPostingId
                            && p.SealedAtUtc != null))
                    .Select(run => run.RootStockPostingId)
                    .ToArrayAsync(ct);
                var hasStandardReplayOverReturn = costMethod == StockCostMethods.Standard
                    && overlappingReplayPostingIds.Length > 0;
                var hasRestatedValuation = group.Any(f =>
                    activeValuations[f.InventoryHistoryId].Any(v => v.StockPostingId != r.PostingId)
                    || valueAdjustmentByHistory.GetValueOrDefault(f.InventoryHistoryId) != 0m);
                var matchesPostedSnapshot = balance.UnitPrice == snapshot.PostedUnitPrice
                    && balance.Cost == snapshot.PostedCost
                    && balance.PriceEvidence == snapshot.PostedPriceEvidence;
                var matchesReplayClearedSnapshot = (hasRestatedValuation || hasStandardReplayOverReturn)
                    && balance.UnitPrice == snapshot.PostedUnitPrice
                    && balance.Cost == snapshot.PostedCost
                    && balance.PriceEvidence is null;
                var matchesReplayReceiptSnapshot = overlappingReplayPostingIds.Length > 0
                    && balance.UnitPrice == balance.Cost
                    && await db.IvTrxHistories.AsNoTracking().AnyAsync(h =>
                        h.StockPostingId.HasValue
                        && overlappingReplayPostingIds.Contains(h.StockPostingId.Value)
                        && h.ToBalLocId == balance.Id
                        && h.EntryRole == "ORIGINAL"
                        && (h.TrxType == IvTrxTypes.MiscellaneousReceipt
                            || h.TrxType == IvTrxTypes.GoodsReceive)
                        && h.UnitPrice == balance.UnitPrice
                        && (balance.PriceEvidence == null
                            || balance.PriceEvidence == "EXPLICIT_COMPANY_BASE_PRICE"
                            || balance.PriceEvidence == h.PriceEvidence), ct);
                if (!matchesPostedSnapshot && !matchesReplayClearedSnapshot && !matchesReplayReceiptSnapshot)
                    throw new ReturnException("Destination operational price evidence changed after PRTN; rollback cannot overwrite it.", IvMasterErrorCode.InUse);
                var quantity = histories.Where(x => x.ToBalLocId == balance.Id).Sum(x => x.ToStdQty ?? 0m);
                if (quantity <= 0m || balance.StdQty < quantity)
                    throw new ReturnException("Insufficient Inventory quantity remains at the exact original destination.", IvMasterErrorCode.InUse);
                var maxOriginalHistoryId = await db.IvTrxHistories.Where(x => x.StockPostingId == r.PostingId)
                    .MaxAsync(x => (int?)x.Id, ct) ?? 0;
                var laterHistory = await db.IvTrxHistories.Where(x => (x.ToBalLocId == balance.Id || x.FromBalLocId == balance.Id)
                    && x.StockPostingId != r.PostingId && x.ReversesHistoryId == null
                    && !db.IvTrxHistories.Any(y => y.ReversesHistoryId == x.Id)
                    && (x.StockPostingId == null ? x.Id > maxOriginalHistoryId
                        : db.StockPostings.Any(p => p.Id == x.StockPostingId && p.SealedAtUtc != null
                            && (p.EffectiveAt > originalPosting.EffectiveAt
                                || (p.EffectiveAt == originalPosting.EffectiveAt && p.PostingSequence > originalPosting.PostingSequence)))))
                    .AnyAsync(ct);
                if (laterHistory) throw new ReturnException("Reverse later active Inventory movements on the PRTN destination first.", IvMasterErrorCode.InUse);
                var qaHoldError = await (qaPhysical ?? DisabledQaPhysicalHoldAuthorization.Instance)
                    .AssertRemainingCoversHoldsAsync(
                        db, scope.CompanyCode, scope.BranchCode!, balance.Id,
                        IvQty.Round(balance.StdQty - quantity), ct);
                if (qaHoldError is not null)
                    throw new ReturnException(qaHoldError, IvMasterErrorCode.InUse);
                balance.StdQty = IvQty.Round(balance.StdQty - quantity); balance.TransDate = context.Posting.EffectiveAt;
                if (matchesPostedSnapshot)
                {
                    balance.UnitPrice = snapshot.PreviousUnitPrice; balance.Cost = snapshot.PreviousCost; balance.PriceEvidence = snapshot.PreviousPriceEvidence;
                }
            }

            reversedHistories = historyWriter.AppendReversal(context, histories, r.DocumentRevision);
            await db.SaveChangesAsync(ct);
            await inventoryPosting.ValuePostingInTransactionAsync(context, ct);
        }
        var originalMovements = await db.ProductionBalLotMovements.Where(x => facts.Select(f => f.ProductionMovementId).Contains(x.Uid)).ToListAsync(ct);
        var legs = facts.Select(f =>
        {
            var original = originalMovements.Single(x => x.Uid == f.ProductionMovementId);
            var effective = effectiveCosts[f.ProductionMovementId];
            return new ProductionStockLeg(pools[original.ProductionBalLotId], ProductionBalLotMovementTypes.ReturnReversal,
                original.Qty, f.BaseQty, r.WorkOrderId, original.WorkOrderMaterialId, original.WorkOrderOperationId,
                original.RouteStepId, link.Uid, ProductionDocumentTypes.ProductionStockReturn, r.Batch.BatchNo.ToString(),
                f.ReturnLineId.ToString(), 0, original.Uid,
                reversedHistories.Single(x => x.ReversesHistoryId == f.InventoryHistoryId).Id,
                effective.TotalCost, original.ValuationStatus ?? ProductionPoolValuationService.Unvalued);
        }).ToArray();
        var movements = await production.ApplyAsync(context, legs, ct); await db.SaveChangesAsync(ct);
        await ProductionPoolValuationService.RecordAsync(context, movements, ct);
        var reversedMaterials = new List<(ProductionStockReturnFact OriginalFact, ProductionMaterialMovement Reversal, long ProductionMovementId, decimal EffectiveTotal)>();
        foreach (var fact in facts)
        {
            var originalMaterial = await db.ProductionMaterialMovements.SingleAsync(x => x.Uid == fact.ProductionMaterialMovementId, ct);
            var effective = effectiveCosts[fact.ProductionMovementId];
            var reversal = new ProductionMaterialMovement
            {
                CompanyCode = originalMaterial.CompanyCode, BranchCode = originalMaterial.BranchCode,
                WorkOrderId = originalMaterial.WorkOrderId, WorkOrderMaterialId = originalMaterial.WorkOrderMaterialId,
                WorkOrderOperationId = originalMaterial.WorkOrderOperationId, MovementType = ProductionMaterialMovementTypes.ReturnReversal,
                MovementDate = context.Posting.EffectiveAt, ItemCode = originalMaterial.ItemCode, Qty = originalMaterial.Qty,
                Uom = originalMaterial.Uom, BaseQty = originalMaterial.BaseQty, BaseUom = originalMaterial.BaseUom,
                ConversionFactorToBase = originalMaterial.ConversionFactorToBase, WarehouseCode = originalMaterial.WarehouseCode,
                LocationCode = originalMaterial.LocationCode, LotNo = originalMaterial.LotNo, LotId = originalMaterial.LotId,
                FromBalLocId = originalMaterial.FromBalLocId, ItemStatus = originalMaterial.ItemStatus,
                InventoryBatchId = originalMaterial.InventoryBatchId, InventoryBatchNo = originalMaterial.InventoryBatchNo,
                InventoryBatchDetailId = originalMaterial.InventoryBatchDetailId, InventoryTrxLineNo = originalMaterial.InventoryTrxLineNo,
                InventoryHistoryId = reversedHistories.Single(x => x.ReversesHistoryId == fact.InventoryHistoryId).Id,
                ProductionBalLotId = originalMaterial.ProductionBalLotId,
                ProductionBalLotMovementId = movements.Single(x => x.OriginalMovementId == fact.ProductionMovementId).Uid,
                UnitCost = effective.UnitCost, TotalCost = effective.TotalCost, PostingLinkId = link.Uid,
                StockPostingId = context.Posting.Id, SourceLineId = fact.ReturnLineId.ToString(), SplitOrdinal = 0,
                OriginalMovementId = originalMaterial.Uid, ReversesMaterialMovementId = originalMaterial.Uid,
                SourceIssueMovementId = originalMaterial.SourceIssueMovementId, Reason = "ROLLBACK",
                Remarks = reason, CreatedDate = context.Posting.PostedAtUtc, CreatedBy = User(scope)
            };
            db.ProductionMaterialMovements.Add(reversal);
            reversedMaterials.Add((fact, reversal,
                movements.Single(x => x.OriginalMovementId == fact.ProductionMovementId).Uid,
                effective.TotalCost));
        }

        // ProductionMaterialMovement.Uid is database-generated. Persist reversal movements first so
        // each append-only return fact can reference the assigned identity in the same transaction.
        await db.SaveChangesAsync(ct);
        foreach (var reversed in reversedMaterials)
        {
            var fact = reversed.OriginalFact;
            db.ProductionStockReturnFacts.Add(new ProductionStockReturnFact
            {
                BatchId = r.BatchId, ReturnLineId = fact.ReturnLineId, StockPostingId = context.Posting.Id,
                ProductionMovementId = reversed.ProductionMovementId,
                ProductionMaterialMovementId = reversed.Reversal.Uid,
                InventoryHistoryId = reversedHistories.Single(x => x.ReversesHistoryId == fact.InventoryHistoryId).Id,
                DestinationBalanceId = fact.DestinationBalanceId, SourceIssueMovementId = fact.SourceIssueMovementId,
                BaseQty = fact.BaseQty, TotalValue = reversed.EffectiveTotal, ReversesFactId = fact.Id
            });
        }
        await db.SaveChangesAsync(ct);
        foreach (var pool in pools.Values)
        {
            var valuation = await db.ProductionPoolValuationRows.SingleAsync(x => x.ProductionBalLotId == pool.Uid, ct);
            if (valuation.TrackedBaseQty != pool.BaseQty || valuation.TrackedValue != pool.TotalCost)
                throw new ProductionPostingInvariantException($"Rollback did not restore Production pool {pool.Uid} quantity/value.");
        }
        return replayInvResult;
    }
}
