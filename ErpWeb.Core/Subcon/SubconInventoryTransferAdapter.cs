using ErpWeb.Core.Inventory;
using ErpWeb.Core.Numbering;
using ErpWeb.Core.Purchase;
using ErpWeb.Core.StockLedger;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Subcon;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Subcon;

/// <summary>
/// Gate G3 atomic Inventory custody adapter for non-lot, same-SKU Subcon Send-Out and Receive-Back.
/// Owns a single SQL transaction + BranchStockTransactionLock + single Inventory TR batch + single V2 StockPosting root.
/// Fails closed on lot-controlled items, disabled policy flags, and unsupported historical replay shapes.
/// </summary>
public sealed class SubconInventoryTransferAdapter : ISubconInventorySourceAdapter
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IIvInventoryPostingService _inventoryPosting;
    private readonly IRunningNumberService _numbers;
    private readonly IUomConversionService _uomConverter;
    private readonly IInventorySoftReservationReader? _softReservations;
    private readonly IProcurementApprovalGuard? _approval;

    /// <summary>Test-only crash-injection hook invoked after Subcon links/allocations/status are staged, before seal/commit.</summary>
    internal Action? TestHookAfterSubconLinkWrite { get; set; }

    public SubconInventoryTransferAdapter(
        IDbContextFactory<AppDbContext> dbFactory,
        IIvInventoryPostingService inventoryPosting,
        IRunningNumberService numbers,
        IUomConversionService uomConverter,
        IInventorySoftReservationReader? softReservations = null,
        IProcurementApprovalGuard? approval = null)
    {
        _dbFactory = dbFactory;
        _inventoryPosting = inventoryPosting;
        _numbers = numbers;
        _uomConverter = uomConverter;
        _softReservations = softReservations;
        _approval = approval;
    }

    public bool SupportsLiveCustodyPosting => true;

    public Task<SubconResult> ValidateBeforePostAsync(SubconDispatchDto dispatch, CancellationToken cancellationToken = default) =>
        Task.FromResult(SubconResult.OkDispatch(dispatch));

    public Task<SubconResult> PostAsync(SubconDispatchDto dispatch, CancellationToken cancellationToken = default) =>
        Task.FromResult(SubconResult.Fail(SubconMessages.CompanyBranchRequired));

    public Task<SubconResult> RollbackAsync(SubconDispatchDto dispatch, CancellationToken cancellationToken = default) =>
        Task.FromResult(SubconResult.Fail(SubconMessages.CompanyBranchRequired));

    public Task<SubconResult> ValidateReceiptBeforePostAsync(SubconReceiptDto receipt, CancellationToken cancellationToken = default) =>
        Task.FromResult(SubconResult.OkReceipt(receipt));

    public Task<SubconResult> PostReceiptAsync(SubconReceiptDto receipt, CancellationToken cancellationToken = default) =>
        Task.FromResult(SubconResult.Fail(SubconMessages.CompanyBranchRequired));

    public Task<SubconResult> RollbackReceiptAsync(SubconReceiptDto receipt, CancellationToken cancellationToken = default) =>
        Task.FromResult(SubconResult.Fail(SubconMessages.CompanyBranchRequired));

    public async Task<SubconResult> PostAsync(
        SubconKeyCommand command,
        SubconDispatchDto loaded,
        InventoryTenantScope scope,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(scope.BranchCode))
            return SubconResult.Fail(SubconMessages.CompanyBranchRequired);

        var docNo = (command.DocNo ?? string.Empty).Trim();
        var requestId = command.RequestId is { } rid && rid != Guid.Empty ? rid : Guid.NewGuid();

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        StockPostingContext? postingContext = null;
        try
        {
            await new BranchStockTransactionLock().AcquireAsync(
                db, scope.CompanyCode, scope.BranchCode, cancellationToken);

            var policy = await LoadPublishedPolicyAsync(db, scope.CompanyCode, cancellationToken, holdLock: true);
            var entity = await LockDispatchAsync(db, scope, docNo, cancellationToken);
            if (entity is null)
            {
                await tx.RollbackAsync(cancellationToken);
                return SubconResult.Fail(SubconMessages.DispatchNotFound);
            }

            // Idempotent timeout recovery when caller supplies an explicit RequestId.
            if (command.RequestId is { } explicitReqId && explicitReqId != Guid.Empty)
            {
                var priorByReq = await db.SubconPostingLinks.AsNoTracking()
                    .SingleOrDefaultAsync(x => x.CompanyCode == scope.CompanyCode
                                               && x.BranchCode == scope.BranchCode
                                               && x.DocKind == SubconPostingDocKinds.Dispatch
                                               && x.PostingRole == SubconPostingRoles.Primary
                                               && x.RequestId == explicitReqId,
                        cancellationToken);
                if (priorByReq is not null)
                {
                    if (priorByReq.DocId != entity.Uid)
                    {
                        await tx.RollbackAsync(cancellationToken);
                        return SubconResult.Fail(SubconMessages.RequestIdConflict);
                    }

                    var primarySealed = await IsLinkedPostingSealedAsync(
                        db, scope, priorByReq.StockPostingId, SubconPostingRoles.Primary, cancellationToken);
                    await tx.RollbackAsync(cancellationToken);
                    if (primarySealed
                        && SubconStatuses.IsPosted(entity.Status)
                        && entity.DocumentRevision == priorByReq.DocumentRevision)
                    {
                        return SubconResult.OkDispatch(
                            MapPostedDispatch(entity, priorByReq),
                            info: $"Posted send-out {entity.DocNo} (TR Batch {priorByReq.TrxBatchNo}).");
                    }

                    return SubconResult.Fail(SubconMessages.ChangedReload);
                }
            }

            if (policy is null || !policy.SubconEnabled || !policy.InventoryCustodyPostEnabled)
            {
                await tx.RollbackAsync(cancellationToken);
                return SubconResult.Fail(SubconBlockedReasons.PostingNotEnabled);
            }

            if (!SubconModes.IsInventory(entity.Mode))
            {
                await tx.RollbackAsync(cancellationToken);
                return SubconResult.Fail(SubconBlockedReasons.NoProductionCustody);
            }

            if (!SubconStatuses.CanEdit(entity.Status))
            {
                await tx.RollbackAsync(cancellationToken);
                return SubconResult.Fail(SubconMessages.OnlyNewPostable);
            }

            if (Stale(entity.RowVersion, command.RowVersion))
            {
                await tx.RollbackAsync(cancellationToken);
                return SubconResult.Fail(SubconMessages.ChangedReload);
            }

            if (entity.Lines.Count == 0)
            {
                await tx.RollbackAsync(cancellationToken);
                return SubconResult.Fail(SubconMessages.LineRequired);
            }

            if (entity.SupplierCode.Trim().Length > 20 ||
                !await db.PoSuppliers.AsNoTracking().AnyAsync(x => x.CompanyCode == scope.CompanyCode
                    && x.BranchCode == scope.BranchCode && x.SuppCode == entity.SupplierCode && x.IsActive, cancellationToken))
            {
                await tx.RollbackAsync(cancellationToken);
                return SubconResult.Fail(SubconMessages.SupplierRequired);
            }

            var poError = await SubconPoLinkPolicy.ValidateAsync(db, scope, entity.SupplierCode,
                entity.PoNo, entity.PoRelNo, entity.PoLineNo, _approval, cancellationToken);
            if (poError is not null)
            {
                await tx.RollbackAsync(cancellationToken);
                return SubconResult.Fail(poError);
            }

            var owners = await db.SubconJobs.AsNoTracking().Where(j => j.CompanyCode == scope.CompanyCode &&
                j.BranchCode == scope.BranchCode && j.PrimaryDispatchDocNo == entity.DocNo)
                .Select(j => j.Uid).ToListAsync(cancellationToken);
            if (owners.Count != (entity.JobId.HasValue ? 1 : 0) ||
                owners.Any(id => id != entity.JobId))
                return SubconResult.Fail("The subcontract job and send-out link are inconsistent. Reconciliation is required.");
            if (entity.JobId is long jobId)
            {
                var job = await db.SubconJobs.AsNoTracking().SingleOrDefaultAsync(x => x.Uid == jobId, cancellationToken);
                if (job is null || job.CompanyCode != scope.CompanyCode || job.BranchCode != scope.BranchCode
                    || job.PrimaryDispatchDocNo != entity.DocNo || job.Status != SubconStatuses.New
                    || SubconJobKinds.IsAssembly(job.JobKind) || job.IsManualKit)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return SubconResult.Fail("This planning-only or inconsistent subcontract job cannot be posted.");
                }
            }

            // Resolve and validate supplier custody warehouse + location (explicit map first; fallback only for <=10-char unmapped suppliers).
            var (binOk, custodyWh, custodyLoc, binErr) = await ResolveSupplierCustodyBinAsync(
                db, scope, policy, entity.SupplierCode, cancellationToken);
            if (!binOk)
            {
                await tx.RollbackAsync(cancellationToken);
                return SubconResult.Fail(binErr!);
            }

            // Validate every line, convert UOM -> BaseQty, resolve non-lot source IvBalLoc, and check soft reservations.
            var orderedLines = entity.Lines.OrderBy(x => x.LineNo).ToList();
            var stagedLines = new List<(SubconDispatchLine Line, IvStockMaster Item, IvBalLoc SourceBal, decimal BaseQty, decimal ConvFactor)>(orderedLines.Count);
            var requiredBaseByBalLoc = new Dictionary<int, decimal>();

            foreach (var line in orderedLines)
            {
                var item = await db.IvStockMasters.AsNoTracking()
                    .SingleOrDefaultAsync(x => x.CompanyCode == scope.CompanyCode
                                               && x.ICode == line.ItemCode
                                               && x.IsActive,
                        cancellationToken);
                if (item is null || !item.StockControl)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return SubconResult.Fail($"Line {line.LineNo}: {SubconMessages.StockControlRequired}");
                }

                if (item.LotControl || !string.IsNullOrWhiteSpace(line.LotNo))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return SubconResult.Fail(SubconBlockedReasons.LotControlled);
                }

                var stdUom = (item.StdUom ?? string.Empty).Trim();
                if (stdUom.Length == 0)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return SubconResult.Fail($"Line {line.LineNo}: item '{item.ICode}' has no base UOM.");
                }

                var (convOk, baseQty, convFactor, convErr) = await ResolveBaseQuantityAsync(
                    scope.CompanyCode, item.ICode, line.Qty, line.Uom, stdUom, cancellationToken);
                if (!convOk)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return SubconResult.Fail($"Line {line.LineNo}: {convErr}");
                }

                var srcWh = (line.WarehouseCode ?? string.Empty).Trim();
                var srcLoc = (line.LocationCode ?? string.Empty).Trim();
                if (await SubconCustodyGuardService.Instance.IsCustodyWarehouseAsync(
                        db, scope.CompanyCode, scope.BranchCode, srcWh, cancellationToken))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return SubconResult.Fail($"Line {line.LineNo}: {SubconCustodyConstants.SourceCustodyBlocked}");
                }

                var status = string.IsNullOrWhiteSpace(line.StockStatus) ? IvItemStatuses.Active : line.StockStatus.Trim().ToUpperInvariant();
                var srcBal = await db.IvBalLocs.AsNoTracking()
                    .SingleOrDefaultAsync(x => x.CompanyCode == scope.CompanyCode
                                               && x.BranchCode == scope.BranchCode
                                               && x.ICode == item.ICode
                                               && x.WhCode == srcWh
                                               && x.LocCode == srcLoc
                                               && x.IStatus == status
                                               && (x.LotNo == null || x.LotNo == "")
                                               && x.LotId == null,
                        cancellationToken);
                if (srcBal is null || srcBal.StdQty <= 0m)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return SubconResult.Fail($"Line {line.LineNo}: insufficient available stock for '{item.ICode}' in {srcWh}/{srcLoc}.");
                }

                requiredBaseByBalLoc[srcBal.Id] = requiredBaseByBalLoc.GetValueOrDefault(srcBal.Id) + baseQty;
                stagedLines.Add((line, item, srcBal, baseQty, convFactor));
            }

            // Honor existing Sales soft reservations (SP / Delivery Request).
            if (_softReservations is not null && requiredBaseByBalLoc.Count > 0)
            {
                var locationScope = string.IsNullOrWhiteSpace(scope.LocationCode) ? scope.BranchCode : scope.LocationCode;
                var reserved = await _softReservations.GetReservedByBalanceAsync(
                    db, scope.CompanyCode, scope.BranchCode, locationScope,
                    requiredBaseByBalLoc.Keys.ToList(), cancellationToken: cancellationToken);
                foreach (var (balId, reqQty) in requiredBaseByBalLoc)
                {
                    var bal = stagedLines.First(x => x.SourceBal.Id == balId).SourceBal;
                    var resQty = reserved.GetValueOrDefault(balId)?.TotalReservedQty ?? 0m;
                    var available = IvQty.Round(bal.StdQty - resQty);
                    if (reqQty > available)
                    {
                        await tx.RollbackAsync(cancellationToken);
                        return SubconResult.Fail(
                            $"Insufficient unreserved stock on balance Id {balId} (on hand {bal.StdQty:0.####}, reserved {resQty:0.####}, required {reqQty:0.####}).");
                    }
                }
            }

            if (entity.DocumentRevision > 0)
            {
                var previous = await FindSealedReversedPrimaryAsync(db, scope, SubconPostingDocKinds.Dispatch,
                    entity.Uid, entity.DocNo, entity.DocumentRevision, cancellationToken);
                if (previous is null)
                    return SubconResult.Fail(SubconMessages.HistoryBoundDraft);
                var details = await db.IvTrxBatchDetails.AsNoTracking().Where(x => x.BatchId == previous.TrxBatchId &&
                    x.CompanyCode == scope.CompanyCode && x.BranchCode == scope.BranchCode).OrderBy(x => x.TrxLineNo).ToArrayAsync(cancellationToken);
                if (previous.EffectiveAt.Date != entity.TrxDate.Date || details.Length != stagedLines.Count ||
                    stagedLines.Where((x, i) => !SameEvidence(details[i].ICode, x.Line.ItemCode) ||
                        details[i].FrStdQty != x.BaseQty || details[i].ToStdQty != x.BaseQty ||
                        x.Line.BaseQty != x.BaseQty || !SameEvidence(details[i].FrStdUom, x.Line.BaseUom) ||
                        !SameEvidence(details[i].FrWarehouse, x.Line.WarehouseCode) || !SameEvidence(details[i].FrLocation, x.Line.LocationCode) ||
                        !SameEvidence(details[i].ToWarehouse, custodyWh) || !SameEvidence(details[i].ToLocation, custodyLoc) ||
                        details[i].FromBalLocId != x.SourceBal.Id).Any())
                    return SubconResult.Fail(SubconMessages.HistoryBoundDraft);
                var oldAllocations = await db.SubconCustodyAllocations.AsNoTracking().Where(x => x.PostingLinkId == previous.Uid)
                    .ToListAsync(cancellationToken);
                if (oldAllocations.Count != stagedLines.Count || oldAllocations.Any(x => x.IsActive ||
                    !SameEvidence(x.SupplierCode, entity.SupplierCode) || x.DispatchId != entity.Uid))
                    return SubconResult.Fail(SubconMessages.HistoryBoundDraft);
            }

            // Stage ONE underlying Inventory TR batch inside the same SQL transaction.
            var batchNo = await _numbers.GetNextAsync(db, scope.CompanyCode, RunningNumberKeys.IvBatch, cancellationToken);
            var now = DateTime.UtcNow;
            var userId = Truncate(scope.UserId, 10);
            var batch = new IvTrxBatch
            {
                CompanyCode = scope.CompanyCode,
                BranchCode = scope.BranchCode,
                BatchNo = batchNo,
                TrxDtTime = entity.TrxDate.Date,
                TrxType = IvTrxTypes.StockTransfer,
                BatchStatus = IvBatchStatuses.New,
                RefNo = Truncate(entity.DocNo, 50),
                Remarks = Truncate($"Subcon Send-Out {entity.DocNo} ({entity.SupplierCode})", 250),
                LocationCode = Truncate(string.IsNullOrWhiteSpace(scope.LocationCode) ? scope.BranchCode : scope.LocationCode, 10),
                CreatedDate = now,
                CreatedBy = userId
            };

            short trxLineNo = 1;
            var detailBySubconLineUid = new Dictionary<long, IvTrxBatchDetail>(stagedLines.Count);
            foreach (var s in stagedLines)
            {
                var stdUom = (s.SourceBal.StdUom ?? s.Item.StdUom ?? s.Line.Uom).Trim();
                var detail = new IvTrxBatchDetail
                {
                    CompanyCode = scope.CompanyCode,
                    BranchCode = scope.BranchCode,
                    BatchNo = batchNo,
                    TrxLineNo = trxLineNo++,
                    TrxType = IvTrxTypes.StockTransfer,
                    ICode = s.Item.ICode,
                    IDesc = Truncate(s.Item.IDesc ?? s.Line.ItemName ?? s.Item.ICode, 200),
                    ProdCode = s.Item.ICode,
                    ProdDesc = Truncate(s.Item.IDesc ?? s.Line.ItemName ?? s.Item.ICode, 200),
                    FromBalLocId = s.SourceBal.Id,
                    FrWarehouse = s.SourceBal.WhCode,
                    FrLocation = s.SourceBal.LocCode,
                    FrLotNo = string.Empty,
                    ToWarehouse = custodyWh,
                    ToLocation = custodyLoc,
                    ToLotNo = string.Empty,
                    FrStdQty = IvQty.Round(s.BaseQty),
                    FrStdUom = stdUom,
                    ToStdQty = IvQty.Round(s.BaseQty),
                    ToStdUom = stdUom,
                    FromLotId = null,
                    IStatus = s.SourceBal.IStatus,
                    IClassCode = s.Item.IClassCode ?? string.Empty,
                    Cost = s.SourceBal.Cost,
                    UnitPrice = IvQty.Round(s.SourceBal.UnitPrice ?? 0m),
                    Remarks = Truncate(s.Line.Remarks, 250),
                    LocationCode = batch.LocationCode
                };
                batch.Details.Add(detail);
                detailBySubconLineUid[s.Line.Uid] = detail;
            }

            db.IvTrxBatches.Add(batch);
            await db.SaveChangesAsync(cancellationToken);

            var replay = await _inventoryPosting.PrepareSubconTransferReplayInTransactionAsync(
                db, scope.CompanyCode, scope.BranchCode, batch.BatchNo, cancellationToken);
            if (replay.Error is not null)
            {
                await tx.RollbackAsync(cancellationToken);
                return SubconResult.Fail(replay.Error);
            }

            // Open ONE V2 StockPosting root for this TR batch (fail closed if V2 ledger/coordinator is inactive).
            var begin = await _inventoryPosting.BeginPostingInTransactionAsync(
                db, scope.CompanyCode, scope.BranchCode, batch.BatchNo,
                reversal: false, effectiveAt: batch.TrxDtTime, cancellationToken);
            postingContext = begin.Context;
            var beginFailure = ValidateBeginPosting(begin);
            if (beginFailure is not null)
            {
                await AbortAndRollbackAsync(postingContext, tx);
                return SubconResult.Fail(beginFailure);
            }

            var postResult = await _inventoryPosting.PostStockTransferInTransactionAsync(
                postingContext, db, scope.CompanyCode, scope.BranchCode, scope.UserId,
                batch.BatchNo, isAuthorizedSubconCaller: true, cancellationToken, replay.Plan);
            if (!postResult.Succeeded)
            {
                await AbortAndRollbackAsync(postingContext, tx);
                return SubconResult.Fail(postResult.ErrorMessage ?? "Stock transfer posting failed.");
            }

            // Record immutable SubconPostingLink + SubconCustodyAllocation inside the same transaction.
            var link = new SubconPostingLink
            {
                CompanyCode = scope.CompanyCode,
                BranchCode = scope.BranchCode,
                DocKind = SubconPostingDocKinds.Dispatch,
                DocId = entity.Uid,
                DocNo = entity.DocNo,
                JobId = entity.JobId,
                DocumentRevision = entity.DocumentRevision,
                PostingRole = SubconPostingRoles.Primary,
                TrxType = IvTrxTypes.StockTransfer,
                TrxBatchId = batch.Id,
                TrxBatchNo = batch.BatchNo,
                StockPostingId = postingContext?.Posting.Id,
                OperationId = postResult.OperationId ?? Guid.NewGuid(),
                RequestId = requestId,
                EffectiveAt = batch.TrxDtTime,
                IsActive = true,
                CreatedDate = now,
                CreatedBy = Truncate(scope.UserId, 20)
            };
            db.SubconPostingLinks.Add(link);
            await db.SaveChangesAsync(cancellationToken);

            foreach (var s in stagedLines)
            {
                var postedDetail = detailBySubconLineUid[s.Line.Uid];
                if (postedDetail.ToBalLocId is not > 0)
                {
                    await AbortAndRollbackAsync(postingContext, tx);
                    return SubconResult.Fail($"Line {s.Line.LineNo}: destination custody balance ID was not materialized.");
                }

                s.Line.BaseUom = (s.SourceBal.StdUom ?? s.Item.StdUom ?? s.Line.Uom).Trim();
                s.Line.BaseQty = IvQty.Round(s.BaseQty);
                s.Line.ConvFactor = s.ConvFactor;
                s.Line.StockStatus = s.SourceBal.IStatus;
                s.Line.IvBalLocId = s.SourceBal.Id;
                s.Line.CustodyWarehouseCode = custodyWh;
                s.Line.CustodyLocationCode = custodyLoc;
                s.Line.CustodyBalLocId = postedDetail.ToBalLocId.Value;

                db.SubconCustodyAllocations.Add(new SubconCustodyAllocation
                {
                    CompanyCode = scope.CompanyCode,
                    BranchCode = scope.BranchCode,
                    JobId = entity.JobId,
                    DispatchId = entity.Uid,
                    DispatchLineId = s.Line.Uid,
                    SupplierCode = entity.SupplierCode,
                    ItemCode = s.Item.ICode,
                    BaseUom = s.Line.BaseUom,
                    StockStatus = s.SourceBal.IStatus,
                    CustodyBalLocId = postedDetail.ToBalLocId.Value,
                    CustodyWarehouseCode = custodyWh,
                    CustodyLocationCode = custodyLoc,
                    DispatchedBaseQty = IvQty.Round(s.BaseQty),
                    ReturnedBaseQty = 0m,
                    ConsumedBaseQty = 0m,
                    ScrapBaseQty = 0m,
                    IsActive = true,
                    PostingLinkId = link.Uid,
                    CreatedDate = now,
                    CreatedBy = Truncate(scope.UserId, 20)
                });
            }

            entity.Status = SubconStatuses.Posted;
            entity.PostedDate = now;
            entity.PostedBy = Truncate(scope.UserId, 20);
            entity.PostedCount += 1;
            entity.ModifiedDate = now;
            entity.ModifiedBy = Truncate(scope.UserId, 20);

            TestHookAfterSubconLinkWrite?.Invoke();

            // Value pending V2 facts (WAC/FIFO/Standard) and seal posting atomically before commit.
            await _inventoryPosting.CompleteSubconTransferInTransactionAsync(postingContext, postResult, cancellationToken);
            postingContext = null;
            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);

            return SubconResult.OkDispatch(MapPostedDispatch(entity, link), info: $"Posted send-out {entity.DocNo} (TR Batch {batch.BatchNo}).");
        }
        catch
        {
            await AbortAndRollbackAsync(postingContext, tx);
            throw;
        }
    }

    public async Task<SubconResult> RollbackAsync(
        SubconKeyCommand command,
        SubconDispatchDto loaded,
        InventoryTenantScope scope,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(scope.BranchCode))
            return SubconResult.Fail(SubconMessages.CompanyBranchRequired);

        var docNo = (command.DocNo ?? string.Empty).Trim();
        var requestId = command.RequestId is { } rid && rid != Guid.Empty ? rid : Guid.NewGuid();

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        StockPostingContext? postingContext = null;
        try
        {
            await new BranchStockTransactionLock().AcquireAsync(
                db, scope.CompanyCode, scope.BranchCode, cancellationToken);

            var entity = await LockDispatchAsync(db, scope, docNo, cancellationToken);
            if (entity is null)
            {
                await tx.RollbackAsync(cancellationToken);
                return SubconResult.Fail(SubconMessages.DispatchNotFound);
            }

            // Idempotent timeout recovery when caller supplies an explicit RequestId for rollback.
            if (command.RequestId is { } explicitReqId && explicitReqId != Guid.Empty)
            {
                var priorByReq = await db.SubconPostingLinks.AsNoTracking()
                    .SingleOrDefaultAsync(x => x.CompanyCode == scope.CompanyCode
                                               && x.BranchCode == scope.BranchCode
                                               && x.DocKind == SubconPostingDocKinds.Dispatch
                                               && x.PostingRole == SubconPostingRoles.Reversal
                                               && x.RequestId == explicitReqId,
                        cancellationToken);
                if (priorByReq is not null)
                {
                    if (priorByReq.DocId != entity.Uid)
                    {
                        await tx.RollbackAsync(cancellationToken);
                        return SubconResult.Fail(SubconMessages.RequestIdConflict);
                    }

                    var reversalSealed = await IsLinkedPostingSealedAsync(
                        db, scope, priorByReq.StockPostingId, SubconPostingRoles.Reversal, cancellationToken);
                    await tx.RollbackAsync(cancellationToken);
                    if (reversalSealed
                        && SubconStatuses.CanEdit(entity.Status)
                        && entity.DocumentRevision == priorByReq.DocumentRevision + 1)
                    {
                        return SubconResult.OkDispatch(
                            MapPostedDispatch(entity, null),
                            info: $"Rolled back send-out {entity.DocNo} (TR Batch {priorByReq.TrxBatchNo}).");
                    }

                    return SubconResult.Fail(SubconMessages.ChangedReload);
                }
            }

            if (!SubconModes.IsInventory(entity.Mode))
            {
                await tx.RollbackAsync(cancellationToken);
                return SubconResult.Fail(SubconBlockedReasons.NoProductionCustody);
            }

            if (!SubconStatuses.IsPosted(entity.Status))
            {
                await tx.RollbackAsync(cancellationToken);
                return SubconResult.Fail(SubconMessages.OnlyPostedRollback);
            }

            if (Stale(entity.RowVersion, command.RowVersion))
            {
                await tx.RollbackAsync(cancellationToken);
                return SubconResult.Fail(SubconMessages.ChangedReload);
            }

            // Refuse rollback if any non-cancelled Receive-Back (draft or posted) still references this dispatch.
            var dependentReceipts = await db.SubconReceiptLines.AsNoTracking()
                .Where(x => x.DispatchId == entity.Uid && x.Receipt.Status != SubconStatuses.Cancelled)
                .Select(x => new { x.Receipt.DocNo, x.Receipt.Status })
                .Distinct()
                .ToListAsync(cancellationToken);
            if (dependentReceipts.Count > 0)
            {
                var docList = string.Join(", ", dependentReceipts.Select(r => $"{r.DocNo} ({r.Status})"));
                await tx.RollbackAsync(cancellationToken);
                return SubconResult.Fail(
                    $"Cannot roll back send-out {entity.DocNo} while receive-back document(s) depend on it: {docList}. Roll back or delete those receive-back document(s) first.");
            }

            var activeLink = await db.SubconPostingLinks
                .SingleOrDefaultAsync(x => x.CompanyCode == scope.CompanyCode
                                           && x.BranchCode == scope.BranchCode
                                           && x.DocKind == SubconPostingDocKinds.Dispatch
                                           && x.DocId == entity.Uid
                                           && x.PostingRole == SubconPostingRoles.Primary
                                           && x.IsActive,
                    cancellationToken);
            if (activeLink is null)
            {
                await tx.RollbackAsync(cancellationToken);
                return SubconResult.Fail("Active posting link for this send-out was not found.");
            }

            var allocations = await LockAllocationsByDispatchAsync(db, entity.Uid, cancellationToken);
            if (!await MatchesDispatchRollbackEvidenceAsync(db, scope, entity, activeLink, allocations, cancellationToken))
            {
                await tx.RollbackAsync(cancellationToken);
                return SubconResult.Fail("The send-out stock transfer or custody allocation no longer matches its posting.");
            }
            if (allocations.Any(a => a.ReturnedBaseQty > 0m || a.ConsumedBaseQty > 0m || a.ScrapBaseQty > 0m))
            {
                await tx.RollbackAsync(cancellationToken);
                return SubconResult.Fail(
                    $"Cannot roll back send-out {entity.DocNo}: supplier custody allocation has already been returned, consumed, or scrapped.");
            }

            var begin = await _inventoryPosting.BeginPostingInTransactionAsync(
                db, scope.CompanyCode, scope.BranchCode, activeLink.TrxBatchNo,
                reversal: true, effectiveAt: activeLink.EffectiveAt, cancellationToken);
            postingContext = begin.Context;
            var beginFailure = ValidateBeginPosting(begin);
            if (beginFailure is not null)
            {
                await AbortAndRollbackAsync(postingContext, tx);
                return SubconResult.Fail(beginFailure);
            }

            if (activeLink.StockPostingId is not > 0 || postingContext!.Posting.ReversesPostingId != activeLink.StockPostingId
                || postingContext.Posting.SourceDocumentId != activeLink.TrxBatchId.ToString(System.Globalization.CultureInfo.InvariantCulture))
            {
                await AbortAndRollbackAsync(postingContext, tx);
                return SubconResult.Fail("The active Subcontract posting link does not match its stock transfer.");
            }
            var rollbackResult = await _inventoryPosting.RollBackStockTransferInTransactionAsync(
                postingContext, db, scope.CompanyCode, scope.BranchCode, scope.UserId,
                activeLink.TrxBatchNo, isAuthorizedSubconCaller: true, cancellationToken);
            if (!rollbackResult.Succeeded)
            {
                await AbortAndRollbackAsync(postingContext, tx);
                return SubconResult.Fail(rollbackResult.ErrorMessage ?? "Stock transfer rollback failed.");
            }

            var now = DateTime.UtcNow;
            var revLink = new SubconPostingLink
            {
                CompanyCode = scope.CompanyCode,
                BranchCode = scope.BranchCode,
                DocKind = SubconPostingDocKinds.Dispatch,
                DocId = entity.Uid,
                DocNo = entity.DocNo,
                JobId = entity.JobId,
                DocumentRevision = entity.DocumentRevision,
                PostingRole = SubconPostingRoles.Reversal,
                TrxType = IvTrxTypes.StockTransfer,
                TrxBatchId = activeLink.TrxBatchId,
                TrxBatchNo = activeLink.TrxBatchNo,
                StockPostingId = postingContext?.Posting.Id,
                OperationId = rollbackResult.OperationId ?? Guid.NewGuid(),
                RequestId = requestId,
                EffectiveAt = activeLink.EffectiveAt,
                IsActive = false,
                CreatedDate = now,
                CreatedBy = Truncate(scope.UserId, 20)
            };
            db.SubconPostingLinks.Add(revLink);
            await db.SaveChangesAsync(cancellationToken);

            activeLink.IsActive = false;
            activeLink.ReversedByLinkId = revLink.Uid;

            foreach (var alloc in allocations)
            {
                alloc.IsActive = false;
                alloc.ModifiedDate = now;
                alloc.ModifiedBy = Truncate(scope.UserId, 20);
            }

            foreach (var line in entity.Lines)
            {
                line.CustodyBalLocId = null;
            }

            entity.Status = SubconStatuses.New;
            entity.DocumentRevision += 1;
            entity.RollbackDate = now;
            entity.RollbackBy = Truncate(scope.UserId, 20);
            entity.RollbackCount += 1;
            entity.ModifiedDate = now;
            entity.ModifiedBy = Truncate(scope.UserId, 20);

            TestHookAfterSubconLinkWrite?.Invoke();

            await _inventoryPosting.CompleteSubconTransferInTransactionAsync(postingContext, rollbackResult, cancellationToken);
            postingContext = null;
            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);

            return SubconResult.OkDispatch(MapPostedDispatch(entity, null), info: $"Rolled back send-out {entity.DocNo} (TR Batch {activeLink.TrxBatchNo}).");
        }
        catch
        {
            await AbortAndRollbackAsync(postingContext, tx);
            throw;
        }
    }

    public async Task<SubconResult> PostReceiptAsync(
        SubconKeyCommand command,
        SubconReceiptDto loaded,
        InventoryTenantScope scope,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(scope.BranchCode))
            return SubconResult.Fail(SubconMessages.CompanyBranchRequired);

        var docNo = (command.DocNo ?? string.Empty).Trim();
        var requestId = command.RequestId is { } rid && rid != Guid.Empty ? rid : Guid.NewGuid();

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        StockPostingContext? postingContext = null;
        try
        {
            await new BranchStockTransactionLock().AcquireAsync(
                db, scope.CompanyCode, scope.BranchCode, cancellationToken);

            var entity = await LockReceiptAsync(db, scope, docNo, cancellationToken);
            if (entity is null)
            {
                await tx.RollbackAsync(cancellationToken);
                return SubconResult.Fail(SubconMessages.ReceiptNotFound);
            }

            if (command.RequestId is { } explicitReqId && explicitReqId != Guid.Empty)
            {
                var priorByReq = await db.SubconPostingLinks.AsNoTracking()
                    .SingleOrDefaultAsync(x => x.CompanyCode == scope.CompanyCode
                                               && x.BranchCode == scope.BranchCode
                                               && x.DocKind == SubconPostingDocKinds.Receipt
                                               && x.PostingRole == SubconPostingRoles.Primary
                                               && x.RequestId == explicitReqId,
                        cancellationToken);
                if (priorByReq is not null)
                {
                    if (priorByReq.DocId != entity.Uid)
                    {
                        await tx.RollbackAsync(cancellationToken);
                        return SubconResult.Fail(SubconMessages.RequestIdConflict);
                    }

                    var primarySealed = await IsLinkedPostingSealedAsync(
                        db, scope, priorByReq.StockPostingId, SubconPostingRoles.Primary, cancellationToken);
                    await tx.RollbackAsync(cancellationToken);
                    if (primarySealed
                        && SubconStatuses.IsPosted(entity.Status)
                        && entity.DocumentRevision == priorByReq.DocumentRevision)
                    {
                        return SubconResult.OkReceipt(
                            MapPostedReceipt(entity, priorByReq),
                            info: $"Posted receive-back {entity.DocNo} (TR Batch {priorByReq.TrxBatchNo}).");
                    }

                    return SubconResult.Fail(SubconMessages.ChangedReload);
                }
            }

            var policy = await LoadPublishedPolicyAsync(db, scope.CompanyCode, cancellationToken);
            if (policy is null || !policy.SubconEnabled || !policy.InventoryCustodyPostEnabled)
            {
                await tx.RollbackAsync(cancellationToken);
                return SubconResult.Fail(SubconBlockedReasons.PostingNotEnabled);
            }

            if (!SubconStatuses.CanEdit(entity.Status))
            {
                await tx.RollbackAsync(cancellationToken);
                return SubconResult.Fail(SubconMessages.OnlyNewPostable);
            }

            if (Stale(entity.RowVersion, command.RowVersion))
            {
                await tx.RollbackAsync(cancellationToken);
                return SubconResult.Fail(SubconMessages.ChangedReload);
            }

            if (entity.Lines.Count == 0)
            {
                await tx.RollbackAsync(cancellationToken);
                return SubconResult.Fail(SubconMessages.LineRequired);
            }

            if (entity.SupplierCode.Trim().Length > 20 ||
                !await db.PoSuppliers.AsNoTracking().AnyAsync(x => x.CompanyCode == scope.CompanyCode &&
                    x.BranchCode == scope.BranchCode && x.SuppCode == entity.SupplierCode, cancellationToken))
                return SubconResult.Fail(SubconMessages.SupplierRequired);

            var orderedLines = entity.Lines.OrderBy(x => x.LineNo).ToList();
            var dispatchLineIds = orderedLines.Select(x => x.DispatchLineId).Distinct().OrderBy(x => x).ToArray();
            var lockedAllocations = await LockAllocationsByDispatchLinesAsync(db, dispatchLineIds, cancellationToken);
            if (lockedAllocations.GroupBy(x => x.DispatchLineId).Any(g => g.Count() != 1))
                return SubconResult.Fail("Duplicate active supplier custody allocations require reconciliation.");
            var allocationsByDispatchLine = lockedAllocations.ToDictionary(x => x.DispatchLineId);

            var stagedLines = new List<(SubconReceiptLine Line, SubconCustodyAllocation Alloc, IvStockMaster Item, decimal BaseQty, decimal ConvFactor, string ToWh, string ToLoc)>(orderedLines.Count);
            if (orderedLines.Select(x => x.LineNo).Distinct().Count() != orderedLines.Count)
            {
                await tx.RollbackAsync(cancellationToken);
                return SubconResult.Fail(SubconMessages.DuplicateLineNo);
            }

            // All affected receipt quantities are read after the branch/allocation locks.
            var historical = await db.SubconReceiptLines.AsNoTracking()
                .Where(x => dispatchLineIds.Contains(x.DispatchLineId) && x.ReceiptId != entity.Uid
                    && (x.Receipt.Status == SubconStatuses.Posted || x.Receipt.Status == SubconStatuses.New))
                .Select(x => new { x.DispatchLineId, x.DispatchId, x.Qty, x.BaseQty, x.Uom,
                    x.Receipt.Status, x.Receipt.CompanyCode, x.Receipt.BranchCode, x.Receipt.SupplierCode })
                .ToListAsync(cancellationToken);
            var remainingByLine = new Dictionary<long, SubconReturnQuantity.Remaining>();

            foreach (var line in orderedLines)
            {
                if (line.Dispatch.CompanyCode != scope.CompanyCode || line.Dispatch.BranchCode != scope.BranchCode ||
                    line.DispatchLine.DispatchId != line.DispatchId || !SubconModes.IsInventory(line.Dispatch.Mode) ||
                    !SubconStatuses.IsPosted(line.Dispatch.Status))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return SubconResult.Fail($"Line {line.LineNo}: {SubconMessages.DispatchMustBePosted}");
                }

                if (!string.Equals(line.Dispatch.SupplierCode, entity.SupplierCode, StringComparison.OrdinalIgnoreCase))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return SubconResult.Fail($"Line {line.LineNo}: receive-back supplier must match the send-out supplier.");
                }

                if (entity.TrxDate.Date < line.Dispatch.TrxDate.Date)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return SubconResult.Fail($"Line {line.LineNo}: receive-back date ({entity.TrxDate:yyyy-MM-dd}) cannot precede send-out date ({line.Dispatch.TrxDate:yyyy-MM-dd}).");
                }

                if (!allocationsByDispatchLine.TryGetValue(line.DispatchLineId, out var alloc) || !alloc.IsActive)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return SubconResult.Fail($"Line {line.LineNo}: no active supplier custody allocation found for {line.Dispatch.DocNo} line {line.DispatchLine.LineNo}.");
                }

                var item = await db.IvStockMasters.AsNoTracking()
                    .SingleOrDefaultAsync(x => x.CompanyCode == scope.CompanyCode && x.ICode == alloc.ItemCode && x.IsActive,
                        cancellationToken);
                if (item is null || !item.StockControl)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return SubconResult.Fail($"Line {line.LineNo}: {SubconMessages.StockControlRequired}");
                }

                if (item.LotControl)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return SubconResult.Fail(SubconBlockedReasons.LotControlled);
                }

                if (alloc.CompanyCode != scope.CompanyCode || alloc.BranchCode != scope.BranchCode ||
                    alloc.DispatchId != line.DispatchId || alloc.SupplierCode != entity.SupplierCode ||
                    !SameEvidence(line.Uom, line.DispatchLine.Uom) ||
                    !SameEvidence(alloc.ItemCode, line.DispatchLine.ItemCode) ||
                    !SameEvidence(alloc.BaseUom, line.DispatchLine.BaseUom) ||
                    line.DispatchLine.BaseQty != alloc.DispatchedBaseQty)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return SubconResult.Fail($"Line {line.LineNo}: dispatch quantity or custody evidence is inconsistent. Review this dispatch.");
                }

                if (!remainingByLine.TryGetValue(line.DispatchLineId, out var remaining))
                {
                    var activeLink = await db.SubconPostingLinks.AsNoTracking()
                        .SingleOrDefaultAsync(x => x.Uid == alloc.PostingLinkId, cancellationToken);
                    if (activeLink is null || !MatchesActiveLink(activeLink, scope.CompanyCode, scope.BranchCode!,
                        SubconPostingDocKinds.Dispatch, line.DispatchId, line.Dispatch.DocNo,
                        line.Dispatch.DocumentRevision, line.Dispatch.TrxDate) ||
                        !await IsLinkedPostingSealedAsync(db, scope, activeLink.StockPostingId, SubconPostingRoles.Primary, cancellationToken))
                    {
                        await tx.RollbackAsync(cancellationToken);
                        return SubconResult.Fail($"Line {line.LineNo}: active dispatch posting evidence was not found.");
                    }

                    var rows = historical.Where(x => x.DispatchLineId == line.DispatchLineId).ToArray();
                    var posted = rows.Where(x => x.Status == SubconStatuses.Posted).ToArray();
                    if (rows.Any(x => x.DispatchId != line.DispatchId || x.CompanyCode != scope.CompanyCode ||
                            x.BranchCode != scope.BranchCode || x.SupplierCode != entity.SupplierCode ||
                            !SameEvidence(x.Uom, line.DispatchLine.Uom) || !SubconReturnQuantity.IsValidQty(x.Qty) || x.Qty <= 0m) ||
                        posted.Any(x => x.BaseQty is not > 0m) ||
                        !SubconReturnQuantity.TryValidateHistory(line.DispatchLine.Qty, alloc.DispatchedBaseQty,
                            posted.Sum(x => x.Qty), posted.Sum(x => x.BaseQty!.Value), alloc.ReturnedBaseQty, posted.Length,
                            alloc.ConsumedBaseQty, alloc.ScrapBaseQty, out remaining))
                    {
                        await tx.RollbackAsync(cancellationToken);
                        return SubconResult.Fail($"Line {line.LineNo}: historical return quantities are inconsistent. Review the dispatch before receiving.");
                    }

                    // Draft reservations are enforced at Save; posting allocates against actual posted custody.
                    // In a legacy over-reserved state, the branch lock lets the first valid post win;
                    // subsequent posts fail the same remaining entered/base validation.
                }

                decimal baseQty;
                SubconReturnQuantity.Remaining next;
                if (entity.DocumentRevision > 0)
                {
                    // A reversed receipt keeps its immutable entered/base evidence.
                    baseQty = line.BaseQty.GetValueOrDefault();
                    if (!SubconReturnQuantity.TryApplyExact(remaining, line.Qty, baseQty, out next))
                    {
                        await tx.RollbackAsync(cancellationToken);
                        return SubconResult.Fail($"Line {line.LineNo}: original receipt quantity cannot be reposted unchanged. Cancel and copy it.");
                    }
                }
                else if (!SubconReturnQuantity.TryAllocate(remaining, line.Qty, out baseQty, out next))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return SubconResult.Fail($"Line {line.LineNo}: {SubconMessages.OverReturn}");
                }
                remainingByLine[line.DispatchLineId] = next;
                var convFactor = decimal.Round(baseQty / line.Qty, 6, MidpointRounding.AwayFromZero);
                if (convFactor > 999999999999.999999m)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return SubconResult.Fail($"Line {line.LineNo}: return conversion factor exceeds the supported range.");
                }

                var toWh = (string.IsNullOrWhiteSpace(line.ToWarehouseCode) ? line.DispatchLine.WarehouseCode : line.ToWarehouseCode ?? string.Empty).Trim();
                var toLoc = (string.IsNullOrWhiteSpace(line.ToLocationCode) ? line.DispatchLine.LocationCode : line.ToLocationCode ?? string.Empty).Trim();
                var destWh = await db.IvWarehouses.AsNoTracking()
                    .SingleOrDefaultAsync(x => x.CompanyCode == scope.CompanyCode
                                               && x.BranchCode == scope.BranchCode
                                               && x.WarehouseCode == toWh
                                               && x.IsActive,
                        cancellationToken);
                if (destWh is null)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return SubconResult.Fail($"Line {line.LineNo}: destination warehouse '{toWh}' was not found or is inactive.");
                }

                if (SubconCustodyGuardService.IsCustodyWarehouseType(destWh.WarehouseType))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return SubconResult.Fail($"Line {line.LineNo}: {SubconMessages.ReceiveDestinationCustodyForbidden}");
                }

                if (toLoc.Length > 0)
                {
                    var destLocValid = await db.IvLocations.AsNoTracking()
                        .AnyAsync(x => x.CompanyCode == scope.CompanyCode
                                       && x.BranchCode == scope.BranchCode
                                       && x.WarehouseCode == toWh
                                       && x.LocCode == toLoc
                                       && x.IsActive,
                            cancellationToken);
                    if (!destLocValid)
                    {
                        await tx.RollbackAsync(cancellationToken);
                        return SubconResult.Fail($"Line {line.LineNo}: destination location '{toLoc}' was not found in warehouse '{toWh}'.");
                    }
                }


                stagedLines.Add((line, alloc, item, baseQty, convFactor, toWh, toLoc));
            }

            if (entity.DocumentRevision > 0)
            {
                var previous = await FindSealedReversedPrimaryAsync(db, scope, SubconPostingDocKinds.Receipt,
                    entity.Uid, entity.DocNo, entity.DocumentRevision, cancellationToken);
                if (previous is null) return SubconResult.Fail(SubconMessages.HistoryBoundDraft);
                var details = await db.IvTrxBatchDetails.AsNoTracking().Where(x => x.BatchId == previous.TrxBatchId &&
                    x.CompanyCode == scope.CompanyCode && x.BranchCode == scope.BranchCode).OrderBy(x => x.TrxLineNo).ToArrayAsync(cancellationToken);
                if (previous.EffectiveAt.Date != entity.TrxDate.Date || details.Length != stagedLines.Count ||
                    stagedLines.Where((x, i) => !SameEvidence(details[i].ICode, x.Alloc.ItemCode) ||
                        details[i].FrStdQty != x.BaseQty || details[i].ToStdQty != x.BaseQty ||
                        !SameEvidence(details[i].FrStdUom, x.Alloc.BaseUom) || !SameEvidence(details[i].IStatus, x.Alloc.StockStatus) ||
                        details[i].FromBalLocId != x.Alloc.CustodyBalLocId ||
                        !SameEvidence(details[i].FrWarehouse, x.Alloc.CustodyWarehouseCode) ||
                        !SameEvidence(details[i].FrLocation, x.Alloc.CustodyLocationCode) ||
                        !SameEvidence(details[i].ToWarehouse, x.ToWh) || !SameEvidence(details[i].ToLocation, x.ToLoc)).Any())
                    return SubconResult.Fail(SubconMessages.HistoryBoundDraft);
            }

            // Stage ONE underlying Inventory TR batch (Supplier Custody -> Company Warehouse).
            var batchNo = await _numbers.GetNextAsync(db, scope.CompanyCode, RunningNumberKeys.IvBatch, cancellationToken);
            var now = DateTime.UtcNow;
            var userId = Truncate(scope.UserId, 10);
            var batch = new IvTrxBatch
            {
                CompanyCode = scope.CompanyCode,
                BranchCode = scope.BranchCode,
                BatchNo = batchNo,
                TrxDtTime = entity.TrxDate.Date,
                TrxType = IvTrxTypes.StockTransfer,
                BatchStatus = IvBatchStatuses.New,
                RefNo = Truncate(entity.DocNo, 50),
                Remarks = Truncate($"Subcon Receive-Back {entity.DocNo} ({entity.SupplierCode})", 250),
                LocationCode = Truncate(string.IsNullOrWhiteSpace(scope.LocationCode) ? scope.BranchCode : scope.LocationCode, 10),
                CreatedDate = now,
                CreatedBy = userId
            };

            short trxLineNo = 1;
            var detailByReceiptLineUid = new Dictionary<long, IvTrxBatchDetail>(stagedLines.Count);
            foreach (var s in stagedLines)
            {
                var detail = new IvTrxBatchDetail
                {
                    CompanyCode = scope.CompanyCode,
                    BranchCode = scope.BranchCode,
                    BatchNo = batchNo,
                    TrxLineNo = trxLineNo++,
                    TrxType = IvTrxTypes.StockTransfer,
                    ICode = s.Item.ICode,
                    IDesc = Truncate(s.Item.IDesc ?? s.Item.ICode, 200),
                    ProdCode = s.Item.ICode,
                    ProdDesc = Truncate(s.Item.IDesc ?? s.Item.ICode, 200),
                    FromBalLocId = s.Alloc.CustodyBalLocId,
                    FrWarehouse = s.Alloc.CustodyWarehouseCode,
                    FrLocation = s.Alloc.CustodyLocationCode,
                    FrLotNo = string.Empty,
                    ToWarehouse = s.ToWh,
                    ToLocation = s.ToLoc,
                    ToLotNo = string.Empty,
                    FrStdQty = IvQty.Round(s.BaseQty),
                    FrStdUom = s.Alloc.BaseUom,
                    ToStdQty = IvQty.Round(s.BaseQty),
                    ToStdUom = s.Alloc.BaseUom,
                    FromLotId = null,
                    IStatus = s.Alloc.StockStatus,
                    IClassCode = s.Item.IClassCode ?? string.Empty,
                    Remarks = Truncate(s.Line.Remarks, 250),
                    LocationCode = batch.LocationCode
                };
                batch.Details.Add(detail);
                detailByReceiptLineUid[s.Line.Uid] = detail;
            }

            db.IvTrxBatches.Add(batch);
            await db.SaveChangesAsync(cancellationToken);

            var replay = await _inventoryPosting.PrepareSubconTransferReplayInTransactionAsync(
                db, scope.CompanyCode, scope.BranchCode, batch.BatchNo, cancellationToken);
            if (replay.Error is not null)
            {
                await tx.RollbackAsync(cancellationToken);
                return SubconResult.Fail(replay.Error);
            }

            var begin = await _inventoryPosting.BeginPostingInTransactionAsync(
                db, scope.CompanyCode, scope.BranchCode, batch.BatchNo,
                reversal: false, effectiveAt: batch.TrxDtTime, cancellationToken);
            postingContext = begin.Context;
            var beginFailure = ValidateBeginPosting(begin);
            if (beginFailure is not null)
            {
                await AbortAndRollbackAsync(postingContext, tx);
                return SubconResult.Fail(beginFailure);
            }

            var postResult = await _inventoryPosting.PostStockTransferInTransactionAsync(
                postingContext, db, scope.CompanyCode, scope.BranchCode, scope.UserId,
                batch.BatchNo, isAuthorizedSubconCaller: true, cancellationToken, replay.Plan);
            if (!postResult.Succeeded)
            {
                await AbortAndRollbackAsync(postingContext, tx);
                return SubconResult.Fail(postResult.ErrorMessage ?? "Receive-back stock transfer posting failed.");
            }

            var link = new SubconPostingLink
            {
                CompanyCode = scope.CompanyCode,
                BranchCode = scope.BranchCode,
                DocKind = SubconPostingDocKinds.Receipt,
                DocId = entity.Uid,
                DocNo = entity.DocNo,
                DocumentRevision = entity.DocumentRevision,
                PostingRole = SubconPostingRoles.Primary,
                TrxType = IvTrxTypes.StockTransfer,
                TrxBatchId = batch.Id,
                TrxBatchNo = batch.BatchNo,
                StockPostingId = postingContext?.Posting.Id,
                OperationId = postResult.OperationId ?? Guid.NewGuid(),
                RequestId = requestId,
                EffectiveAt = batch.TrxDtTime,
                IsActive = true,
                CreatedDate = now,
                CreatedBy = Truncate(scope.UserId, 20)
            };
            db.SubconPostingLinks.Add(link);

            foreach (var s in stagedLines)
            {
                var postedDetail = detailByReceiptLineUid[s.Line.Uid];
                s.Line.BaseQty = IvQty.Round(s.BaseQty);
                s.Line.ConvFactor = s.ConvFactor;
                s.Line.ToWarehouseCode = s.ToWh;
                s.Line.ToLocationCode = s.ToLoc;
                s.Line.ToBalLocId = postedDetail.ToBalLocId;

                s.Alloc.ReturnedBaseQty = IvQty.Round(s.Alloc.ReturnedBaseQty + s.BaseQty);
                s.Alloc.ModifiedDate = now;
                s.Alloc.ModifiedBy = Truncate(scope.UserId, 20);
            }

            entity.Status = SubconStatuses.Posted;
            entity.PostedDate = now;
            entity.PostedBy = Truncate(scope.UserId, 20);
            entity.PostedCount += 1;
            entity.ModifiedDate = now;
            entity.ModifiedBy = Truncate(scope.UserId, 20);

            TestHookAfterSubconLinkWrite?.Invoke();

            await _inventoryPosting.CompleteSubconTransferInTransactionAsync(postingContext, postResult, cancellationToken);
            postingContext = null;
            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);

            return SubconResult.OkReceipt(MapPostedReceipt(entity, link), info: $"Posted receive-back {entity.DocNo} (TR Batch {batch.BatchNo}).");
        }
        catch
        {
            await AbortAndRollbackAsync(postingContext, tx);
            throw;
        }
    }

    public async Task<SubconResult> RollbackReceiptAsync(
        SubconKeyCommand command,
        SubconReceiptDto loaded,
        InventoryTenantScope scope,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(scope.BranchCode))
            return SubconResult.Fail(SubconMessages.CompanyBranchRequired);

        var docNo = (command.DocNo ?? string.Empty).Trim();
        var requestId = command.RequestId is { } rid && rid != Guid.Empty ? rid : Guid.NewGuid();

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        StockPostingContext? postingContext = null;
        try
        {
            await new BranchStockTransactionLock().AcquireAsync(
                db, scope.CompanyCode, scope.BranchCode, cancellationToken);

            var policy = await LoadPublishedPolicyAsync(db, scope.CompanyCode, cancellationToken, holdLock: true);
            var entity = await LockReceiptAsync(db, scope, docNo, cancellationToken);
            if (entity is null)
            {
                await tx.RollbackAsync(cancellationToken);
                return SubconResult.Fail(SubconMessages.ReceiptNotFound);
            }

            // Idempotent timeout recovery when caller supplies an explicit RequestId for receipt rollback.
            if (command.RequestId is { } explicitReqId && explicitReqId != Guid.Empty)
            {
                var priorByReq = await db.SubconPostingLinks.AsNoTracking()
                    .SingleOrDefaultAsync(x => x.CompanyCode == scope.CompanyCode
                                               && x.BranchCode == scope.BranchCode
                                               && x.DocKind == SubconPostingDocKinds.Receipt
                                               && x.PostingRole == SubconPostingRoles.Reversal
                                               && x.RequestId == explicitReqId,
                        cancellationToken);
                if (priorByReq is not null)
                {
                    if (priorByReq.DocId != entity.Uid)
                    {
                        await tx.RollbackAsync(cancellationToken);
                        return SubconResult.Fail(SubconMessages.RequestIdConflict);
                    }

                    var reversalSealed = await IsLinkedPostingSealedAsync(
                        db, scope, priorByReq.StockPostingId, SubconPostingRoles.Reversal, cancellationToken);
                    await tx.RollbackAsync(cancellationToken);
                    if (reversalSealed
                        && SubconStatuses.CanEdit(entity.Status)
                        && entity.DocumentRevision == priorByReq.DocumentRevision + 1)
                    {
                        return SubconResult.OkReceipt(
                            MapPostedReceipt(entity, null),
                            info: $"Rolled back receive-back {entity.DocNo} (TR Batch {priorByReq.TrxBatchNo}).");
                    }

                    return SubconResult.Fail(SubconMessages.ChangedReload);
                }
            }

            if (policy is null || !policy.SubconEnabled || !policy.InventoryCustodyPostEnabled)
            {
                await tx.RollbackAsync(cancellationToken);
                return SubconResult.Fail(SubconBlockedReasons.PostingNotEnabled);
            }

            if (!SubconStatuses.IsPosted(entity.Status))
            {
                await tx.RollbackAsync(cancellationToken);
                return SubconResult.Fail(SubconMessages.OnlyPostedRollback);
            }

            if (Stale(entity.RowVersion, command.RowVersion))
            {
                await tx.RollbackAsync(cancellationToken);
                return SubconResult.Fail(SubconMessages.ChangedReload);
            }

            var activeLink = await db.SubconPostingLinks
                .SingleOrDefaultAsync(x => x.CompanyCode == scope.CompanyCode
                                           && x.BranchCode == scope.BranchCode
                                           && x.DocKind == SubconPostingDocKinds.Receipt
                                           && x.DocId == entity.Uid
                                           && x.PostingRole == SubconPostingRoles.Primary
                                           && x.IsActive,
                    cancellationToken);
            if (activeLink is null)
            {
                await tx.RollbackAsync(cancellationToken);
                return SubconResult.Fail("Active posting link for this receive-back was not found.");
            }

            var dispatchLineIds = entity.Lines.Select(x => x.DispatchLineId).Distinct().OrderBy(x => x).ToArray();
            var lockedAllocations = await LockAllocationsByDispatchLinesAsync(db, dispatchLineIds, cancellationToken);
            if (lockedAllocations.GroupBy(x => x.DispatchLineId).Any(g => g.Count() != 1))
                return SubconResult.Fail("Duplicate active supplier custody allocations require reconciliation.");
            var allocationsByDispatchLine = lockedAllocations.ToDictionary(x => x.DispatchLineId);

            if (!await MatchesReceiptRollbackEvidenceAsync(db, scope, entity, activeLink, allocationsByDispatchLine, cancellationToken))
            {
                await tx.RollbackAsync(cancellationToken);
                return SubconResult.Fail("The receive-back stock transfer or custody allocation no longer matches its posting.");
            }

            // Reversing a receipt removes company stock. Honor the existing sales/DR reservations.
            if (_softReservations is not null)
            {
                var required = entity.Lines.GroupBy(x => x.ToBalLocId!.Value)
                    .ToDictionary(g => g.Key, g => g.Sum(x => x.BaseQty!.Value));
                var balances = await db.IvBalLocs.AsNoTracking()
                    .Where(x => x.CompanyCode == scope.CompanyCode && x.BranchCode == scope.BranchCode &&
                        required.Keys.Contains(x.Id)).ToDictionaryAsync(x => x.Id, cancellationToken);
                var locationScope = string.IsNullOrWhiteSpace(scope.LocationCode) ? scope.BranchCode : scope.LocationCode;
                var reserved = await _softReservations.GetReservedByBalanceAsync(db, scope.CompanyCode, scope.BranchCode,
                    locationScope, required.Keys.ToList(), cancellationToken: cancellationToken);
                if (required.Any(kv =>
                {
                    if (!balances.TryGetValue(kv.Key, out var bal) || !reserved.TryGetValue(kv.Key, out var amounts))
                        return false; // The existing inventory rollback owns missing-stock validation.
                    var salesOrDrReserved = IvQty.Round(amounts.NewSpReservedQty + amounts.DrReservedQty);
                    var remaining = IvQty.Round(bal.StdQty - kv.Value);
                    // Let the existing inventory rollback report its own QA-hold violation.
                    return salesOrDrReserved > 0m && remaining >= amounts.QaPhysicalHoldReservedQty &&
                        remaining < amounts.TotalReservedQty;
                }))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return SubconResult.Fail("This return would use stock reserved for another document. Review the reservation before trying again.");
                }
            }

            var begin = await _inventoryPosting.BeginPostingInTransactionAsync(
                db, scope.CompanyCode, scope.BranchCode, activeLink.TrxBatchNo,
                reversal: true, effectiveAt: activeLink.EffectiveAt, cancellationToken);
            postingContext = begin.Context;
            var beginFailure = ValidateBeginPosting(begin);
            if (beginFailure is not null)
            {
                await AbortAndRollbackAsync(postingContext, tx);
                return SubconResult.Fail(ExplainReceiptRollbackFailure(beginFailure));
            }

            if (activeLink.StockPostingId is not > 0 || postingContext!.Posting.ReversesPostingId != activeLink.StockPostingId
                || postingContext.Posting.SourceDocumentId != activeLink.TrxBatchId.ToString(System.Globalization.CultureInfo.InvariantCulture))
            {
                await AbortAndRollbackAsync(postingContext, tx);
                return SubconResult.Fail("The active Subcontract posting link does not match its stock transfer.");
            }
            var rollbackResult = await _inventoryPosting.RollBackStockTransferInTransactionAsync(
                postingContext, db, scope.CompanyCode, scope.BranchCode, scope.UserId,
                activeLink.TrxBatchNo, isAuthorizedSubconCaller: true, cancellationToken);
            if (!rollbackResult.Succeeded)
            {
                await AbortAndRollbackAsync(postingContext, tx);
                return SubconResult.Fail(ExplainReceiptRollbackFailure(rollbackResult.ErrorMessage ?? "Receive-back stock transfer rollback failed."));
            }

            var now = DateTime.UtcNow;
            var revLink = new SubconPostingLink
            {
                CompanyCode = scope.CompanyCode,
                BranchCode = scope.BranchCode,
                DocKind = SubconPostingDocKinds.Receipt,
                DocId = entity.Uid,
                DocNo = entity.DocNo,
                DocumentRevision = entity.DocumentRevision,
                PostingRole = SubconPostingRoles.Reversal,
                TrxType = IvTrxTypes.StockTransfer,
                TrxBatchId = activeLink.TrxBatchId,
                TrxBatchNo = activeLink.TrxBatchNo,
                StockPostingId = postingContext?.Posting.Id,
                OperationId = rollbackResult.OperationId ?? Guid.NewGuid(),
                RequestId = requestId,
                EffectiveAt = activeLink.EffectiveAt,
                IsActive = false,
                CreatedDate = now,
                CreatedBy = Truncate(scope.UserId, 20)
            };
            db.SubconPostingLinks.Add(revLink);
            await db.SaveChangesAsync(cancellationToken);

            activeLink.IsActive = false;
            activeLink.ReversedByLinkId = revLink.Uid;

            foreach (var line in entity.Lines)
            {
                var lineBase = line.BaseQty ?? line.Qty;
                if (!allocationsByDispatchLine.TryGetValue(line.DispatchLineId, out var alloc)
                    || alloc.ReturnedBaseQty < lineBase)
                {
                    await AbortAndRollbackAsync(postingContext, tx);
                    return SubconResult.Fail($"Line {line.LineNo}: supplier custody allocation mismatch during rollback.");
                }

                alloc.ReturnedBaseQty = IvQty.Round(alloc.ReturnedBaseQty - lineBase);
                alloc.ModifiedDate = now;
                alloc.ModifiedBy = Truncate(scope.UserId, 20);
                line.ToBalLocId = null;
            }

            entity.Status = SubconStatuses.New;
            entity.DocumentRevision += 1;
            entity.RollbackDate = now;
            entity.RollbackBy = Truncate(scope.UserId, 20);
            entity.RollbackCount += 1;
            entity.ModifiedDate = now;
            entity.ModifiedBy = Truncate(scope.UserId, 20);

            TestHookAfterSubconLinkWrite?.Invoke();

            await _inventoryPosting.CompleteSubconTransferInTransactionAsync(postingContext, rollbackResult, cancellationToken);
            postingContext = null;
            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);

            return SubconResult.OkReceipt(MapPostedReceipt(entity, null), info: $"Rolled back receive-back {entity.DocNo} (TR Batch {activeLink.TrxBatchNo}).");
        }
        catch
        {
            await AbortAndRollbackAsync(postingContext, tx);
            throw;
        }
    }

    private static string ExplainReceiptRollbackFailure(string error)
    {
        // Preserve the existing WAC replay guard; only add operator guidance at the Subcon boundary.
        const string unsupportedCustodyReplay = "Backdated WAC replay cannot yet cross a subcontractor custody transfer.";
        return string.Equals(error, unsupportedCustodyReplay, StringComparison.Ordinal)
            ? error + " Review later posted subcontract movements. Reverse later linked receive-backs latest-first where stock, period and QA controls permit, then retry. If still blocked, ask a supervisor to review the posting history."
            : error;
    }
    private static bool SameEvidence(string? first, string? second) =>
        string.Equals(first?.Trim(), second?.Trim(), StringComparison.OrdinalIgnoreCase);

    private static bool MatchesActiveLink(SubconPostingLink link, string company, string branch,
        string docKind, long docId, string docNo, int revision, DateTime date) =>
        link.IsActive && link.ReversedByLinkId is null && link.StockPostingId is > 0
        && link.CompanyCode == company && link.BranchCode == branch && link.DocKind == docKind
        && link.DocId == docId && link.DocNo == docNo && link.DocumentRevision == revision
        && link.TrxType == IvTrxTypes.StockTransfer && link.EffectiveAt == date.Date;

    internal static async Task<bool> MatchesDispatchRollbackEvidenceAsync(AppDbContext db, InventoryTenantScope scope,
        SubconDispatch dispatch, SubconPostingLink link, IReadOnlyCollection<SubconCustodyAllocation> allocations,
        CancellationToken cancellationToken)
    {
        if (!MatchesActiveLink(link, scope.CompanyCode, scope.BranchCode!, SubconPostingDocKinds.Dispatch,
                dispatch.Uid, dispatch.DocNo, dispatch.DocumentRevision, dispatch.TrxDate)) return false;
        var lines = dispatch.Lines.OrderBy(l => l.LineNo).ToArray();
        var details = await db.IvTrxBatchDetails.AsNoTracking().Where(d => d.BatchId == link.TrxBatchId
            && d.CompanyCode == scope.CompanyCode && d.BranchCode == scope.BranchCode && d.BatchNo == link.TrxBatchNo)
            .OrderBy(d => d.TrxLineNo).ToArrayAsync(cancellationToken);
        if (lines.Length == 0 || lines.Length != details.Length || lines.Length != allocations.Count
            || lines.Select(l => l.LineNo).Distinct().Count() != lines.Length) return false;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var detail = details[i];
            var matches = allocations.Where(a => a.DispatchLineId == line.Uid).ToArray();
            if (matches.Length != 1) return false;
            var alloc = matches[0];
            if (detail.TrxLineNo != i + 1 || detail.TrxType != IvTrxTypes.StockTransfer
                || line.BaseQty is not > 0m || line.IvBalLocId is not > 0 || line.CustodyBalLocId is not > 0
                || detail.FrStdQty != line.BaseQty || detail.ToStdQty != line.BaseQty
                || detail.FromBalLocId != line.IvBalLocId || detail.ToBalLocId != line.CustodyBalLocId
                || !SameEvidence(detail.ICode, line.ItemCode) || !SameEvidence(detail.FrStdUom, line.BaseUom)
                || !SameEvidence(detail.ToStdUom, line.BaseUom) || !SameEvidence(detail.IStatus, line.StockStatus)
                || alloc.CompanyCode != scope.CompanyCode || alloc.BranchCode != scope.BranchCode
                || alloc.DispatchId != dispatch.Uid || alloc.PostingLinkId != link.Uid || !alloc.IsActive
                || alloc.CustodyBalLocId != line.CustodyBalLocId || alloc.DispatchedBaseQty != line.BaseQty
                || !SameEvidence(alloc.SupplierCode, dispatch.SupplierCode) || !SameEvidence(alloc.ItemCode, line.ItemCode)
                || !SameEvidence(alloc.BaseUom, line.BaseUom) || !SameEvidence(alloc.StockStatus, line.StockStatus)
                || !SameEvidence(alloc.CustodyWarehouseCode, line.CustodyWarehouseCode)
                || !SameEvidence(alloc.CustodyLocationCode, line.CustodyLocationCode)
                || !SameEvidence(detail.ToWarehouse, line.CustodyWarehouseCode)
                || !SameEvidence(detail.ToLocation, line.CustodyLocationCode)) return false;
        }
        return true;
    }

    internal static async Task<bool> MatchesReceiptRollbackEvidenceAsync(AppDbContext db, InventoryTenantScope scope,
        SubconReceipt receipt, SubconPostingLink link, IReadOnlyDictionary<long, SubconCustodyAllocation> allocations,
        CancellationToken cancellationToken)
    {
        if (!MatchesActiveLink(link, scope.CompanyCode, scope.BranchCode!, SubconPostingDocKinds.Receipt,
                receipt.Uid, receipt.DocNo, receipt.DocumentRevision, receipt.TrxDate)) return false;
        var lines = receipt.Lines.OrderBy(l => l.LineNo).ToArray();
        var details = await db.IvTrxBatchDetails.AsNoTracking().Where(d => d.BatchId == link.TrxBatchId
            && d.CompanyCode == scope.CompanyCode && d.BranchCode == scope.BranchCode && d.BatchNo == link.TrxBatchNo)
            .OrderBy(d => d.TrxLineNo).ToArrayAsync(cancellationToken);
        if (lines.Length == 0 || lines.Length != details.Length
            || lines.Select(l => l.LineNo).Distinct().Count() != lines.Length) return false;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var detail = details[i];
            if (!allocations.TryGetValue(line.DispatchLineId, out var alloc) || !alloc.IsActive
                || alloc.CompanyCode != scope.CompanyCode || alloc.BranchCode != scope.BranchCode
                || alloc.DispatchId != line.DispatchId || !SameEvidence(alloc.SupplierCode, receipt.SupplierCode)
                || detail.TrxLineNo != i + 1 || detail.TrxType != IvTrxTypes.StockTransfer
                || line.BaseQty is not > 0m || line.ToBalLocId is not > 0
                || detail.FrStdQty != line.BaseQty || detail.ToStdQty != line.BaseQty
                || detail.FromBalLocId != alloc.CustodyBalLocId || detail.ToBalLocId != line.ToBalLocId
                || !SameEvidence(detail.ICode, alloc.ItemCode) || !SameEvidence(detail.FrStdUom, alloc.BaseUom)
                || !SameEvidence(detail.ToStdUom, alloc.BaseUom) || !SameEvidence(detail.IStatus, alloc.StockStatus)
                || !SameEvidence(detail.FrWarehouse, alloc.CustodyWarehouseCode)
                || !SameEvidence(detail.FrLocation, alloc.CustodyLocationCode)
                || !SameEvidence(detail.ToWarehouse, line.ToWarehouseCode)
                || !SameEvidence(detail.ToLocation, line.ToLocationCode)) return false;
        }
        return lines.GroupBy(l => l.DispatchLineId).All(g =>
            allocations[g.Key].ReturnedBaseQty >= g.Sum(l => l.BaseQty!.Value));
    }

    private static string? ValidateBeginPosting(StockPostingBeginResult begin)
    {
        if (begin.Error is { Code: StockLedgerErrorCodes.ValuationRequired })
            return SubconBlockedReasons.V2LedgerRequired;
        if (begin.Error is not null)
            return begin.Error.Message;
        if (!begin.LedgerEnabled || begin.Context is null)
            return SubconBlockedReasons.V2LedgerRequired;
        if (begin.WasReplay)
            return SubconMessages.ChangedReload;
        return null;
    }

    internal static async Task<SubconPostingLink?> FindSealedReversedPrimaryAsync(
        AppDbContext db, InventoryTenantScope scope, string kind, long docId, string docNo,
        int currentRevision, CancellationToken cancellationToken)
    {
        if (currentRevision <= 0) return null;
        var links = await db.SubconPostingLinks.AsNoTracking().Where(x => x.CompanyCode == scope.CompanyCode
            && x.BranchCode == scope.BranchCode && x.DocKind == kind && x.DocId == docId).ToListAsync(cancellationToken);
        if (links.Any(x => x.IsActive)) return null;
        var prior = links.Where(x => x.DocumentRevision == currentRevision - 1 && x.DocNo == docNo).ToArray();
        if (prior.Length != 2) return null;
        if (prior.Count(x => x.PostingRole == SubconPostingRoles.Primary) != 1 ||
            prior.Count(x => x.PostingRole == SubconPostingRoles.Reversal) != 1) return null;
        var primary = prior.Single(x => x.PostingRole == SubconPostingRoles.Primary);
        var reversal = prior.Single(x => x.PostingRole == SubconPostingRoles.Reversal);
        if (primary is null || reversal is null || primary.ReversedByLinkId != reversal.Uid ||
            primary.TrxBatchId != reversal.TrxBatchId || primary.TrxBatchNo != reversal.TrxBatchNo ||
            primary.TrxType != IvTrxTypes.StockTransfer || reversal.TrxType != primary.TrxType ||
            primary.EffectiveAt != reversal.EffectiveAt ||
            !await IsLinkedPostingSealedAsync(db, scope, primary.StockPostingId, SubconPostingRoles.Primary, cancellationToken) ||
            !await IsLinkedPostingSealedAsync(db, scope, reversal.StockPostingId, SubconPostingRoles.Reversal, cancellationToken))
            return null;
        // The real ledger reversal must identify the same sealed primary and TR batch.
        var batchId = primary.TrxBatchId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var primaryId = primary.StockPostingId!.Value;
        if (!await db.StockPostings.AsNoTracking().AnyAsync(p => p.Id == primaryId &&
                p.SourceDocumentId == batchId && p.SourceDocumentType == IvTrxTypes.StockTransfer &&
                p.ReversesPostingId == null, cancellationToken) ||
            !await db.StockPostings.AsNoTracking().AnyAsync(p => p.Id == reversal.StockPostingId!.Value &&
                p.SourceDocumentId == batchId && p.SourceDocumentType == IvTrxTypes.StockTransfer &&
                p.ReversesPostingId == primaryId, cancellationToken))
            return null;
        return primary;
    }

    private static async Task<bool> IsLinkedPostingSealedAsync(
        AppDbContext db,
        InventoryTenantScope scope,
        long? stockPostingId,
        string expectedRole,
        CancellationToken cancellationToken)
    {
        if (stockPostingId is not > 0)
            return false;

        return await db.StockPostings.AsNoTracking()
            .AnyAsync(p => p.Id == stockPostingId.Value
                           && p.CompanyCode == scope.CompanyCode
                           && p.BranchCode == scope.BranchCode
                           && p.PostingRole == expectedRole
                           && p.SealedAtUtc != null,
                cancellationToken);
    }

    internal static async Task<bool> HasImplicitCustodyOwnerAsync(AppDbContext db, InventoryTenantScope scope,
        SubconPolicy policy, string supplierCode, string warehouse, string location, CancellationToken cancellationToken)
    {
        if (!SameEvidence(policy.DefaultCustodyWarehouseCode, warehouse) ||
            SameEvidence(supplierCode, location) || location.Length > 10) return false;
        return await db.PoSuppliers.AsNoTracking().AnyAsync(s => s.CompanyCode == scope.CompanyCode &&
            s.BranchCode == scope.BranchCode && s.SuppCode == location && s.IsActive &&
            !db.SubconSupplierCustodyMaps.Any(m => m.CompanyCode == scope.CompanyCode &&
                m.BranchCode == scope.BranchCode && m.SupplierCode == s.SuppCode && m.IsActive), cancellationToken);
    }

    private static async Task<(bool Ok, string CustodyWh, string CustodyLoc, string? Error)> ResolveSupplierCustodyBinAsync(
        AppDbContext db,
        InventoryTenantScope scope,
        SubconPolicy policy,
        string rawSupplierCode,
        CancellationToken cancellationToken)
    {
        var supplierCode = (rawSupplierCode ?? string.Empty).Trim();
        var activeMap = await db.SubconSupplierCustodyMaps.AsNoTracking()
            .SingleOrDefaultAsync(x => x.CompanyCode == scope.CompanyCode
                                       && x.BranchCode == scope.BranchCode
                                       && x.SupplierCode == supplierCode
                                       && x.IsActive,
                cancellationToken);

        string custodyWh;
        string custodyLoc;
        if (activeMap is not null)
        {
            custodyWh = activeMap.CustodyWarehouseCode.Trim();
            custodyLoc = activeMap.CustodyLocationCode.Trim();
        }
        else
        {
            custodyWh = (policy.DefaultCustodyWarehouseCode ?? string.Empty).Trim();
            if (custodyWh.Length == 0)
                return (false, string.Empty, string.Empty, SubconMessages.CustodyWarehouseRequired);

            if (supplierCode.Length > 10)
            {
                return (false, string.Empty, string.Empty,
                    $"{SubconMessages.SupplierCustodyMapRequired} (Supplier '{supplierCode}' exceeds the 10-character location code limit.)");
            }

            custodyLoc = supplierCode;
        }

        var whRow = await db.IvWarehouses.AsNoTracking()
            .SingleOrDefaultAsync(x => x.CompanyCode == scope.CompanyCode
                                       && x.BranchCode == scope.BranchCode
                                       && x.WarehouseCode == custodyWh
                                       && x.IsActive,
                cancellationToken);
        if (whRow is null || !SubconCustodyGuardService.IsCustodyWarehouseType(whRow.WarehouseType))
            return (false, string.Empty, string.Empty, SubconMessages.CustodyWarehouseRequired);

        if (activeMap is null)
        {
            var binClaimedByOther = await db.SubconSupplierCustodyMaps.AsNoTracking()
                .AnyAsync(x => x.CompanyCode == scope.CompanyCode
                               && x.BranchCode == scope.BranchCode
                               && x.IsActive
                               && x.CustodyWarehouseCode == whRow.WarehouseCode
                               && x.CustodyLocationCode == custodyLoc
                               && x.SupplierCode != supplierCode,
                    cancellationToken);
            if (binClaimedByOther)
                return (false, string.Empty, string.Empty, $"{SubconMessages.CustodyBinCollision} ({whRow.WarehouseCode}/{custodyLoc})");
        }

        if (await HasImplicitCustodyOwnerAsync(db, scope, policy, supplierCode, whRow.WarehouseCode,
                custodyLoc, cancellationToken) ||
            await db.SubconCustodyAllocations.AsNoTracking().AnyAsync(x => x.CompanyCode == scope.CompanyCode &&
                x.BranchCode == scope.BranchCode && x.IsActive && x.SupplierCode != supplierCode &&
                x.CustodyWarehouseCode == whRow.WarehouseCode && x.CustodyLocationCode == custodyLoc &&
                x.DispatchedBaseQty - x.ReturnedBaseQty - x.ConsumedBaseQty - x.ScrapBaseQty > 0m, cancellationToken))
            return (false, string.Empty, string.Empty, SubconMessages.CustodyBinCollision);

        var locRow = await db.IvLocations.AsNoTracking()
            .SingleOrDefaultAsync(x => x.CompanyCode == scope.CompanyCode
                                       && x.BranchCode == scope.BranchCode
                                       && x.WarehouseCode == whRow.WarehouseCode
                                       && x.LocCode == custodyLoc
                                       && x.IsActive,
                cancellationToken);
        if (locRow is null)
        {
            var prefix = activeMap is not null
                ? SubconMessages.SupplierCustodyMapRequired
                : SubconMessages.CustodyLocationRequired;
            return (false, string.Empty, string.Empty, $"{prefix} ({whRow.WarehouseCode}/{custodyLoc})");
        }

        return (true, whRow.WarehouseCode, locRow.LocCode, null);
    }

    private async Task AbortAndRollbackAsync(
        StockPostingContext? postingContext,
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx)
    {
        if (postingContext is not null)
        {
            try
            {
                await _inventoryPosting.AbortPostingInTransactionAsync(postingContext, CancellationToken.None);
            }
            catch
            {
                // Preserve original exception while guaranteeing transaction rollback.
            }
        }

        try
        {
            await tx.RollbackAsync(CancellationToken.None);
        }
        catch
        {
            // Ignore double-rollback if connection already closed.
        }
    }

    private async Task<(bool Ok, decimal BaseQty, decimal ConvFactor, string? Error)> ResolveBaseQuantityAsync(
        string companyCode,
        string itemCode,
        decimal enteredQty,
        string enteredUom,
        string baseUom,
        CancellationToken cancellationToken)
    {
        if (enteredQty <= 0m)
            return (false, 0m, 0m, SubconMessages.QtyRequired);

        var from = (enteredUom ?? string.Empty).Trim();
        var to = (baseUom ?? string.Empty).Trim();
        if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
        {
            var rounded = IvQty.Round(enteredQty);
            return rounded > 0m
                ? (true, rounded, 1m, null)
                : (false, 0m, 0m, SubconMessages.QtyRequired);
        }

        var result = await _uomConverter.ConvertAsync(companyCode, itemCode, enteredQty, from, to, cancellationToken);
        if (!result.Succeeded || result.Quantity <= 0m)
            return (false, 0m, 0m, result.FailureMessage ?? SubconMessages.UomConversionInvalid);

        var baseQty = IvQty.Round(result.Quantity);
        if (baseQty <= 0m)
            return (false, 0m, 0m, SubconMessages.UomConversionInvalid);

        var factor = decimal.Round(baseQty / enteredQty, 6, MidpointRounding.AwayFromZero);
        return (true, baseQty, factor, null);
    }

    private static async Task<SubconPolicy?> LoadPublishedPolicyAsync(
        AppDbContext db, string companyCode, CancellationToken cancellationToken, bool holdLock = false)
    {
        if (holdLock && db.Database.IsSqlServer())
        {
            return await db.SubconPolicies.FromSqlInterpolated(
                    $"SELECT * FROM dbo.SubconPolicy WITH (HOLDLOCK) WHERE CompanyCode = {companyCode} AND IsPublished = 1")
                .AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        }

        return await db.SubconPolicies.AsNoTracking()
            .SingleOrDefaultAsync(x => x.CompanyCode == companyCode && x.IsPublished, cancellationToken);
    }

    private static async Task<SubconDispatch?> LockDispatchAsync(
        AppDbContext db, InventoryTenantScope scope, string docNo, CancellationToken cancellationToken)
    {
        if (db.Database.IsSqlServer())
        {
            await db.SubconDispatches
                .FromSqlInterpolated(
                    $"SELECT * FROM dbo.SubconDispatch WITH (UPDLOCK, HOLDLOCK) WHERE CompanyCode = {scope.CompanyCode} AND BranchCode = {scope.BranchCode!} AND DocNo = {docNo}")
                .AsNoTracking()
                .FirstOrDefaultAsync(cancellationToken);
        }

        return await db.SubconDispatches
            .Include(x => x.Lines)
            .SingleOrDefaultAsync(
                x => x.CompanyCode == scope.CompanyCode && x.BranchCode == scope.BranchCode && x.DocNo == docNo,
                cancellationToken);
    }

    private static async Task<SubconReceipt?> LockReceiptAsync(
        AppDbContext db, InventoryTenantScope scope, string docNo, CancellationToken cancellationToken)
    {
        if (db.Database.IsSqlServer())
        {
            await db.SubconReceipts
                .FromSqlInterpolated(
                    $"SELECT * FROM dbo.SubconReceipt WITH (UPDLOCK, HOLDLOCK) WHERE CompanyCode = {scope.CompanyCode} AND BranchCode = {scope.BranchCode!} AND DocNo = {docNo}")
                .AsNoTracking()
                .FirstOrDefaultAsync(cancellationToken);
        }

        return await db.SubconReceipts
            .Include(x => x.Lines).ThenInclude(x => x.Dispatch)
            .Include(x => x.Lines).ThenInclude(x => x.DispatchLine)
            .SingleOrDefaultAsync(
                x => x.CompanyCode == scope.CompanyCode && x.BranchCode == scope.BranchCode && x.DocNo == docNo,
                cancellationToken);
    }

    private static async Task<List<SubconCustodyAllocation>> LockAllocationsByDispatchAsync(
        AppDbContext db, long dispatchId, CancellationToken cancellationToken)
    {
        if (db.Database.IsSqlServer())
        {
            await db.SubconCustodyAllocations
                .FromSqlInterpolated(
                    $"SELECT * FROM dbo.SubconCustodyAllocation WITH (UPDLOCK, HOLDLOCK) WHERE DispatchId = {dispatchId} AND IsActive = 1 ORDER BY UID")
                .AsNoTracking()
                .ToListAsync(cancellationToken);
        }

        return await db.SubconCustodyAllocations
            .Where(x => x.DispatchId == dispatchId && x.IsActive)
            .OrderBy(x => x.Uid)
            .ToListAsync(cancellationToken);
    }

    private static async Task<List<SubconCustodyAllocation>> LockAllocationsByDispatchLinesAsync(
        AppDbContext db, long[] dispatchLineIds, CancellationToken cancellationToken)
    {
        if (db.Database.IsSqlServer())
        {
            foreach (var lineId in dispatchLineIds.OrderBy(x => x))
            {
                await db.SubconCustodyAllocations
                    .FromSqlInterpolated(
                        $"SELECT * FROM dbo.SubconCustodyAllocation WITH (UPDLOCK, HOLDLOCK) WHERE DispatchLineId = {lineId} AND IsActive = 1")
                    .AsNoTracking()
                    .FirstOrDefaultAsync(cancellationToken);
            }
        }

        return await db.SubconCustodyAllocations
            .Where(x => dispatchLineIds.Contains(x.DispatchLineId) && x.IsActive)
            .OrderBy(x => x.Uid)
            .ToListAsync(cancellationToken);
    }

    private static SubconDispatchDto MapPostedDispatch(SubconDispatch entity, SubconPostingLink? activeLink) => new()
    {
        DocNo = entity.DocNo,
        TrxDate = entity.TrxDate,
        Status = entity.Status,
        Mode = entity.Mode,
        SupplierCode = entity.SupplierCode,
        SupplierName = entity.SupplierName,
        PromisedReturnDate = entity.PromisedReturnDate,
        PoNo = entity.PoNo,
        PoRelNo = entity.PoRelNo,
        PoLineNo = entity.PoLineNo,
        Remarks = entity.Remarks,
        DocumentRevision = entity.DocumentRevision,
        PostedDate = entity.PostedDate,
        PostedBy = entity.PostedBy,
        PostedTrxBatchNo = activeLink?.TrxBatchNo,
        PostedOperationId = activeLink?.OperationId,
        CanPost = SubconStatuses.CanEdit(entity.Status),
        CanRollback = SubconStatuses.IsPosted(entity.Status),
        RowVersion = entity.RowVersion,
        Lines = entity.Lines.OrderBy(x => x.LineNo).Select(x => new SubconDispatchLineDto
        {
            LineNo = x.LineNo,
            ItemCode = x.ItemCode,
            ItemName = x.ItemName,
            Uom = x.Uom,
            BaseUom = x.BaseUom,
            Qty = x.Qty,
            BaseQty = x.BaseQty,
            StockStatus = x.StockStatus,
            WarehouseCode = x.WarehouseCode,
            LocationCode = x.LocationCode,
            CustodyWarehouseCode = x.CustodyWarehouseCode,
            CustodyLocationCode = x.CustodyLocationCode,
            CustodyBalLocId = x.CustodyBalLocId,
            LotNo = x.LotNo,
            WorkOrderNo = x.WorkOrderNo,
            OperationCode = x.OperationCode,
            PromisedReturnDate = x.PromisedReturnDate,
            Remarks = x.Remarks
        }).ToArray(),
        PostBlockedReason = string.Empty
    };

    private static SubconReceiptDto MapPostedReceipt(SubconReceipt entity, SubconPostingLink? activeLink) => new()
    {
        ReceiptPurpose = entity.ReceiptPurpose,
        DocNo = entity.DocNo,
        TrxDate = entity.TrxDate,
        Status = entity.Status,
        SupplierCode = entity.SupplierCode,
        SupplierName = entity.SupplierName,
        Remarks = entity.Remarks,
        DocumentRevision = entity.DocumentRevision,
        PostedDate = entity.PostedDate,
        PostedBy = entity.PostedBy,
        PostedTrxBatchNo = activeLink?.TrxBatchNo,
        PostedOperationId = activeLink?.OperationId,
        CanPost = SubconStatuses.CanEdit(entity.Status),
        CanRollback = SubconStatuses.IsPosted(entity.Status),
        RowVersion = entity.RowVersion,
        Lines = entity.Lines.OrderBy(x => x.LineNo).Select(x => new SubconReceiptLineDto
        {
            LineNo = x.LineNo,
            DispatchDocNo = x.Dispatch?.DocNo ?? string.Empty,
            PoReference = x.Dispatch?.PoNo,
            DispatchLineNo = x.DispatchLine?.LineNo ?? 0,
            ItemCode = x.DispatchLine?.ItemCode,
            ItemName = x.DispatchLine?.ItemName,
            Qty = x.Qty,
            Uom = x.Uom,
            BaseQty = x.BaseQty,
            ToWarehouseCode = x.ToWarehouseCode,
            ToLocationCode = x.ToLocationCode
        }).ToArray(),
        PostBlockedReason = string.Empty
    };

    private static bool Stale(byte[] stored, byte[]? incoming) =>
        stored is { Length: > 0 }
        && (incoming is not { Length: > 0 } || !stored.SequenceEqual(incoming));

    private static string Truncate(string? value, int max)
    {
        var s = (value ?? string.Empty).Trim();
        return s.Length <= max ? s : s[..max];
    }
}
