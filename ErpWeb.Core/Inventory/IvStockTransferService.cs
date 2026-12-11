using ErpWeb.Core.Menus;
using ErpWeb.Core.Numbering;
using ErpWeb.Core.Services;
using ErpWeb.Core.StockLedger;
using ErpWeb.Core.Subcon;
using ErpWeb.Core.Transactions;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Repositories.Inventory;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ErpWeb.Core.Inventory;

public sealed class IvStockTransferService : IIvStockTransferService
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IInventoryTenantContext _tenant;
    private readonly IAccessRightService _accessRights;
    private readonly IRunningNumberService _runningNumbers;
    private readonly ICurrentDateService _dates;
    private readonly IIvStockMasterRepository _stockMasters;
    private readonly IIvStockCommonRepository _common;
    private readonly IIvStockTransactionRepository _transactions;
    private readonly IIvStockPostingRepository _postingRepo;
    private readonly IIvInventoryPostingService _posting;
    private readonly ILogger<IvStockTransferService> _logger;

    public IvStockTransferService(
        IDbContextFactory<AppDbContext> dbFactory,
        IInventoryTenantContext tenant,
        IAccessRightService accessRights,
        IRunningNumberService runningNumbers,
        ICurrentDateService dates,
        IIvStockMasterRepository stockMasters,
        IIvStockCommonRepository common,
        IIvStockTransactionRepository transactions,
        IIvStockPostingRepository postingRepo,
        IIvInventoryPostingService posting,
        ILogger<IvStockTransferService> logger)
    {
        _dbFactory = dbFactory;
        _tenant = tenant;
        _accessRights = accessRights;
        _runningNumbers = runningNumbers;
        _dates = dates;
        _stockMasters = stockMasters;
        _common = common;
        _transactions = transactions;
        _postingRepo = postingRepo;
        _posting = posting;
        _logger = logger;
    }

    public async Task<IvStockTransferOperationResult> PeekNextBatchNoAsync(
        CancellationToken cancellationToken = default)
    {
        var context = ValidateUserContext();
        if (context.Error is not null)
        {
            return IvStockTransferOperationResult.Fail(context.Error);
        }

        if (!await _accessRights.CanAsync(MenuCodes.InventoryStockTransfer, PermissionCodes.Access, cancellationToken))
        {
            return IvStockTransferOperationResult.Fail("Not authorized.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var peek = await _runningNumbers.PeekNextAsync(db, context.CompanyCode!, RunningNumberKeys.IvBatch, cancellationToken);
        return IvStockTransferOperationResult.OkPeek(peek);
    }

    public async Task<IvStockTransferOperationResult> GetLookupsAsync(
        CancellationToken cancellationToken = default)
    {
        var context = ValidateUserContext();
        if (context.Error is not null)
        {
            return IvStockTransferOperationResult.Fail(context.Error);
        }

        if (!await _accessRights.CanAsync(MenuCodes.InventoryStockTransfer, PermissionCodes.Access, cancellationToken))
        {
            return IvStockTransferOperationResult.Fail("Not authorized.");
        }

        var items = await _stockMasters.ListActiveForLookupAsync(context.CompanyCode!, cancellationToken);
        var warehouses = await _common.ListActiveWarehousesAsync(
            context.CompanyCode!,
            context.BranchCode!,
            cancellationToken);

        return IvStockTransferOperationResult.OkLookups(
            items.Select(x => new IvStockLookupRow
            {
                ICode = x.ICode,
                IDesc = x.IDesc,
                IClassCode = x.IClassCode,
                StdUom = x.StdUom,
                DefWarehouse = x.DefWarehouse,
                DefLocation = x.DefLocation,
                LotControl = x.LotControl,
                PurchasePrice = x.PurchasePrice
            }).ToList(),
            warehouses.Select(x => new IvWarehouseLookupRow
            {
                WarehouseCode = x.WarehouseCode,
                WarehouseDesc = x.WarehouseDesc
            }).ToList());
    }

    public async Task<IvStockTransferOperationResult> SearchAsync(
        IvStockTransferListQuery? query,
        CancellationToken cancellationToken = default)
    {
        var context = ValidateUserContext();
        if (context.Error is not null)
        {
            return IvStockTransferOperationResult.Fail(context.Error);
        }

        if (!await _accessRights.CanAsync(MenuCodes.InventoryStockTransfer, PermissionCodes.Access, cancellationToken))
        {
            return IvStockTransferOperationResult.Fail("Not authorized.");
        }

        query ??= new IvStockTransferListQuery();
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var args = new IvTrxBatchSearchArgs(
            TrxType: IvTrxTypes.StockTransfer,
            SearchText: string.IsNullOrWhiteSpace(query.SearchText) ? null : query.SearchText.Trim(),
            BatchStatus: string.IsNullOrWhiteSpace(query.BatchStatus) ? null : query.BatchStatus.Trim(),
            DateFrom: query.DateFrom,
            DateTo: query.DateTo,
            SortField: query.SortField,
            SortDescending: query.SortDescending,
            Skip: query.Skip,
            Take: query.Take);

        var (rows, total) = await _transactions.SearchPagedAsync(
            db,
            context.CompanyCode!,
            context.BranchCode!,
            args,
            cancellationToken);

        return IvStockTransferOperationResult.OkList(new IvStockTransferListPage
        {
            Rows = rows.Select(x => new IvStockTransferListRow
            {
                Id = x.Id,
                BatchNo = x.BatchNo,
                TrxDate = x.TrxDtTime,
                BatchStatus = x.BatchStatus,
                RefNo = x.RefNo,
                Remarks = x.Remarks,
                LineCount = x.LineCount,
                TotalAmount = decimal.Round(x.TotalAmount, 2),
                CreatedDate = x.CreatedDate,
                CreatedBy = x.CreatedBy,
                ModifiedDate = x.ModifiedDate,
                ModifiedBy = x.ModifiedBy
            }).ToList(),
            TotalCount = total
        });
    }

    public async Task<IvStockTransferOperationResult> GetAsync(
        int batchNo,
        CancellationToken cancellationToken = default)
    {
        var context = ValidateUserContext();
        if (context.Error is not null)
        {
            return IvStockTransferOperationResult.Fail(context.Error);
        }

        if (!await _accessRights.CanAsync(MenuCodes.InventoryStockTransfer, PermissionCodes.Access, cancellationToken))
        {
            return IvStockTransferOperationResult.Fail("Not authorized.");
        }

        if (batchNo <= 0)
        {
            return IvStockTransferOperationResult.Fail("Batch number is required.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var batch = await _transactions.GetByBatchNoAsync(
            db,
            context.CompanyCode!,
            context.BranchCode!,
            batchNo,
            cancellationToken);

        if (batch is null
            || !string.Equals(batch.TrxType, IvTrxTypes.StockTransfer, StringComparison.OrdinalIgnoreCase))
        {
            return IvStockTransferOperationResult.Fail("stock transfer was not found.");
        }

        var itemCodes = batch.Details
            .Select(d => (d.ICode ?? string.Empty).Trim())
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var lotControlByCode = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        if (itemCodes.Count > 0)
        {
            var masters = await db.IvStockMasters
                .AsNoTracking()
                .Where(x => x.CompanyCode == context.CompanyCode && itemCodes.Contains(x.ICode))
                .Select(x => new { x.ICode, x.LotControl })
                .ToListAsync(cancellationToken);
            foreach (var m in masters)
            {
                lotControlByCode[m.ICode] = m.LotControl;
            }
        }

        var balLocIds = batch.Details
            .Where(d => d.FromBalLocId.HasValue)
            .Select(d => d.FromBalLocId!.Value)
            .Distinct()
            .ToList();

        var availableQtyById = new Dictionary<int, decimal>();
        if (balLocIds.Count > 0)
        {
            var balRows = await db.IvBalLocs
                .AsNoTracking()
                .Where(x => balLocIds.Contains(x.Id))
                .Select(x => new { x.Id, x.StdQty })
                .ToListAsync(cancellationToken);
            availableQtyById = balRows.ToDictionary(x => x.Id, x => x.StdQty);
        }

        var lines = batch.Details
            .OrderBy(d => d.TrxLineNo)
            .Select(d =>
            {
                var code = (d.ICode ?? string.Empty).Trim();
                var availableQty = d.FromBalLocId.HasValue
                    && availableQtyById.TryGetValue(d.FromBalLocId.Value, out var aq) ? aq : 0m;
                return new IvStockTransferLineDto
                {
                    LineNo = d.TrxLineNo,
                    FromBalLocId = d.FromBalLocId ?? 0,
                    ICode = code,
                    IDesc = d.IDesc,
                    FrWarehouse = d.FrWarehouse ?? string.Empty,
                    FrLocation = d.FrLocation,
                    FrLotNo = d.FrLotNo,
                    ToWarehouse = d.ToWarehouse ?? string.Empty,
                    ToLocation = d.ToLocation,
                    ToLotNo = d.ToLotNo,
                    LotControl = lotControlByCode.GetValueOrDefault(code),
                    Quantity = d.FrStdQty ?? 0m,
                    Uom = d.FrStdUom,
                    AvailableQty = availableQty,
                    IClassCode = d.IClassCode,
                    IStatus = string.IsNullOrWhiteSpace(d.IStatus) ? IvItemStatuses.Active : d.IStatus,
                    UnitPrice = d.UnitPrice ?? 0m,
                    Remarks = d.Remarks
                };
            })
            .ToList();

        return IvStockTransferOperationResult.OkDocument(new IvStockTransferDocument
        {
            Id = batch.Id,
            BatchNo = batch.BatchNo,
            TrxDate = batch.TrxDtTime,
            BatchStatus = batch.BatchStatus,
            RefNo = batch.RefNo,
            Remark = batch.Remarks,
            Lines = lines
        });
    }

    public async Task<IvStockTransferOperationResult> SaveNewAsync(
        IvStockTransferSaveRequest? request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            return IvStockTransferOperationResult.Fail("Save request is required.");
        }

        var context = ValidateWriteContext();
        if (context.Error is not null)
        {
            return IvStockTransferOperationResult.Fail(context.Error);
        }

        if (!await _accessRights.CanAsync(MenuCodes.InventoryStockTransfer, PermissionCodes.Add, cancellationToken))
        {
            return IvStockTransferOperationResult.Fail("Not authorized.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        // Serialize draft save with posting and month close before reading the
        // period state; close checks for NEW batches under this same branch lock.
        await new BranchStockTransactionLock().AcquireAsync(
            db, context.CompanyCode!, context.BranchCode!, cancellationToken);

        var trxDateForValidation = IvStockMovementRules.ResolveDraftMovementDate(request.TrxDate, _dates.Today);
        var validatedResult = await ValidateLinesAsync(
            db,
            request.Lines,
            context.CompanyCode!,
            context.BranchCode!,
            trxDateForValidation,
            priorToLotNoByLine: null,
            cancellationToken);
        if (validatedResult.ErrorMessage is not null)
        {
            return IvStockTransferOperationResult.Fail(validatedResult.ErrorMessage);
        }

        var batchNo = await _runningNumbers.GetNextAsync(
            db,
            context.CompanyCode!,
            RunningNumberKeys.IvBatch,
            cancellationToken);

        var now = DateTime.UtcNow;
        var userId = Truncate(context.UserId!, 10);
        var refNo = NormalizeRefNo(request.RefNo, batchNo);
        var trxDate = IvStockMovementRules.ResolveDraftMovementDate(request.TrxDate, _dates.Today);

        if (await IvPeriodCloseGuard.EnsureOpenAsync(db, context.CompanyCode!, context.BranchCode!, trxDate, cancellationToken) is string periodGuard)
        {
            return IvStockTransferOperationResult.Fail(periodGuard);
        }

        var batch = new IvTrxBatch
        {
            CompanyCode = context.CompanyCode!,
            BranchCode = context.BranchCode!,
            BatchNo = batchNo,
            TrxDtTime = trxDate,
            TrxType = IvTrxTypes.StockTransfer,
            BatchStatus = IvBatchStatuses.New,
            RefNo = refNo,
            Remarks = TruncateOptional(request.Remark, 250),
            LocationCode = context.LocationCode,
            CreatedDate = now,
            CreatedBy = userId
        };

        AddDetails(batch, validatedResult.Lines!, context.CompanyCode!, context.BranchCode!, context.LocationCode, batchNo);

        await _transactions.InsertAsync(db, batch, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        _logger.LogInformation(
            "stock transfer saved. UserId={UserId} CompanyCode={CompanyCode} BranchCode={BranchCode} BatchNo={BatchNo} Lines={LineCount}",
            context.UserId,
            context.CompanyCode,
            context.BranchCode,
            batchNo,
            batch.Details.Count);

        return IvStockTransferOperationResult.OkSaved(batch.Id, batchNo);
    }

    public async Task<IvStockTransferOperationResult> UpdateAsync(
        int batchNo,
        IvStockTransferSaveRequest? request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            return IvStockTransferOperationResult.Fail("Save request is required.");
        }

        if (batchNo <= 0)
        {
            return IvStockTransferOperationResult.Fail("Batch number is required.");
        }

        var context = ValidateWriteContext();
        if (context.Error is not null)
        {
            return IvStockTransferOperationResult.Fail(context.Error);
        }

        if (!await _accessRights.CanAsync(MenuCodes.InventoryStockTransfer, PermissionCodes.Edit, cancellationToken))
        {
            return IvStockTransferOperationResult.Fail("Not authorized.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        // Serialize draft edits with posting and month close before locking the
        // receipt row; close checks for NEW batches under this same branch lock.
        await new BranchStockTransactionLock().AcquireAsync(
            db, context.CompanyCode!, context.BranchCode!, cancellationToken);

        var batch = await _postingRepo.LockBatchForUpdateAsync(
            db,
            context.CompanyCode!,
            context.BranchCode!,
            batchNo,
            cancellationToken);

        if (batch is null
            || !string.Equals(batch.TrxType, IvTrxTypes.StockTransfer, StringComparison.OrdinalIgnoreCase))
        {
            return IvStockTransferOperationResult.Fail("stock transfer was not found.");
        }

        if (batch.DeletedAtUtc is not null)
        {
            return IvStockTransferOperationResult.Fail(
                TransactionLifecycleGuard.ArchivedError(batch.DeletedAtUtc, "This stock transfer")!);
        }

        if (!string.Equals(batch.BatchStatus, IvBatchStatuses.New, StringComparison.OrdinalIgnoreCase))
        {
            return IvStockTransferOperationResult.Fail("Only NEW stock transfers can be edited.");
        }

        if (await SubconCustodyGuardService.Instance.AssertBatchNotSubconOwnedAsync(
                db, context.CompanyCode!, context.BranchCode!, batch.Id, cancellationToken) is string subconOwnedErr)
        {
            return IvStockTransferOperationResult.Fail(subconOwnedErr);
        }

        var existingDetails = await _postingRepo.LoadDetailsForBatchAsync(db, batch.Id, cancellationToken);

        var trxDateForValidation = IvStockMovementRules.ResolveDraftMovementDate(request.TrxDate, _dates.Today);
        var validatedResult = await ValidateLinesAsync(
            db,
            request.Lines,
            context.CompanyCode!,
            context.BranchCode!,
            trxDateForValidation,
            priorToLotNoByLine: existingDetails.ToDictionary(
                d => d.TrxLineNo,
                d => d.ToLotNo ?? string.Empty),
            cancellationToken);
        if (validatedResult.ErrorMessage is not null)
        {
            return IvStockTransferOperationResult.Fail(validatedResult.ErrorMessage);
        }

        var now = DateTime.UtcNow;
        var userId = Truncate(context.UserId!, 10);
        var trxDate = IvStockMovementRules.ResolveDraftMovementDate(request.TrxDate, _dates.Today);
        if (await IvPeriodCloseGuard.EnsureOpenAsync(db, context.CompanyCode!, context.BranchCode!, trxDate, cancellationToken) is string periodGuard)
        {
            return IvStockTransferOperationResult.Fail(periodGuard);
        }
        batch.TrxDtTime = trxDate;
        batch.RefNo = NormalizeRefNo(request.RefNo, batch.BatchNo);
        batch.Remarks = TruncateOptional(request.Remark, 250);
        batch.ModifiedDate = now;
        batch.ModifiedBy = userId;

        db.IvTrxBatchDetails.RemoveRange(existingDetails);
        batch.Details.Clear();
        AddDetails(batch, validatedResult.Lines!, context.CompanyCode!, context.BranchCode!, context.LocationCode, batch.BatchNo);

        if (batch.DeletedAtUtc is not null)
        {
            return IvStockTransferOperationResult.Fail(
                TransactionLifecycleGuard.ArchivedError(batch.DeletedAtUtc, "This stock transfer")!);
        }

        if (!string.Equals(batch.BatchStatus, IvBatchStatuses.New, StringComparison.OrdinalIgnoreCase))
        {
            return IvStockTransferOperationResult.Fail("Only NEW stock transfers can be edited.");
        }

        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        _logger.LogInformation(
            "stock transfer updated. UserId={UserId} CompanyCode={CompanyCode} BranchCode={BranchCode} BatchNo={BatchNo} Lines={LineCount}",
            context.UserId,
            context.CompanyCode,
            context.BranchCode,
            batch.BatchNo,
            batch.Details.Count);

        return IvStockTransferOperationResult.OkSaved(batch.Id, batch.BatchNo);
    }

    public async Task<IvStockTransferOperationResult> DeleteAsync(
        IReadOnlyList<int>? batchNos,
        CancellationToken cancellationToken = default)
    {
        var context = ValidateWriteContext();
        if (context.Error is not null)
        {
            return IvStockTransferOperationResult.Fail(context.Error);
        }

        if (!await _accessRights.CanAsync(MenuCodes.InventoryStockTransfer, PermissionCodes.Delete, cancellationToken))
        {
            return IvStockTransferOperationResult.Fail("Not authorized.");
        }

        var nos = (batchNos ?? Array.Empty<int>())
            .Where(n => n > 0)
            .Distinct()
            .ToList();

        if (nos.Count == 0)
        {
            return IvStockTransferOperationResult.Fail("Select at least one stock transfer.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        await new BranchStockTransactionLock().AcquireAsync(
            db, context.CompanyCode!, context.BranchCode!, cancellationToken);

        foreach (var no in nos)
        {
            var batch = await _postingRepo.LockBatchForUpdateAsync(
                db,
                context.CompanyCode!,
                context.BranchCode!,
                no,
                cancellationToken);

            if (batch is null
                || !string.Equals(batch.TrxType, IvTrxTypes.StockTransfer, StringComparison.OrdinalIgnoreCase))
            {
                return IvStockTransferOperationResult.Fail($"stock transfer {no} was not found.");
            }

            if (batch.DeletedAtUtc is not null)
                continue;

            if (await SubconCustodyGuardService.Instance.AssertBatchNotSubconOwnedAsync(
                    db, context.CompanyCode!, context.BranchCode!, batch.Id, cancellationToken) is string subconOwnedErr)
            {
                return IvStockTransferOperationResult.Fail($"stock transfer {no}: {subconOwnedErr}");
            }

            var deleteError = await TransactionDeleteApplicator.ApplyInventoryBatchAsync(
                db, batch, TransactionDeleteOwnerTypes.InventoryBatch, context.UserId, null, cancellationToken);
            if (deleteError is not null)
                return IvStockTransferOperationResult.Fail($"stock transfer {no}: {deleteError}");

            await db.SaveChangesAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);

        _logger.LogInformation(
            "stock transfer(s) deleted. UserId={UserId} CompanyCode={CompanyCode} BranchCode={BranchCode} Count={Count}",
            context.UserId,
            context.CompanyCode,
            context.BranchCode,
            nos.Count);

        return IvStockTransferOperationResult.Ok();
    }

    public async Task<IvStockTransferOperationResult> CancelAsync(
        IReadOnlyList<int>? batchNos,
        CancellationToken cancellationToken = default)
    {
        var context = ValidateWriteContext();
        if (context.Error is not null)
        {
            return IvStockTransferOperationResult.Fail(context.Error);
        }

        if (!await _accessRights.CanAsync(MenuCodes.InventoryStockTransfer, PermissionCodes.Cancel, cancellationToken))
        {
            return IvStockTransferOperationResult.Fail("Not authorized.");
        }

        var nos = (batchNos ?? Array.Empty<int>())
            .Where(n => n > 0)
            .Distinct()
            .ToList();

        if (nos.Count == 0)
        {
            return IvStockTransferOperationResult.Fail("Select at least one stock transfer.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);

        foreach (var no in nos)
        {
            var batch = await _postingRepo.LockBatchForUpdateAsync(
                db,
                context.CompanyCode!,
                context.BranchCode!,
                no,
                cancellationToken);

            if (batch is null
                || !string.Equals(batch.TrxType, IvTrxTypes.StockTransfer, StringComparison.OrdinalIgnoreCase))
            {
                return IvStockTransferOperationResult.Fail($"stock transfer {no} was not found.");
            }

            if (!string.Equals(batch.BatchStatus, IvBatchStatuses.New, StringComparison.OrdinalIgnoreCase))
            {
                return IvStockTransferOperationResult.Fail(
                    $"stock transfer {no} cannot be cancelled because it is not NEW.");
            }

            batch.BatchStatus = IvBatchStatuses.Cancelled;
            batch.ModifiedDate = DateTime.UtcNow;
            batch.ModifiedBy = Truncate(context.UserId!, 10);
            await db.SaveChangesAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);

        _logger.LogInformation(
            "stock transfer(s) cancelled. UserId={UserId} CompanyCode={CompanyCode} BranchCode={BranchCode} Count={Count}",
            context.UserId,
            context.CompanyCode,
            context.BranchCode,
            nos.Count);

        return IvStockTransferOperationResult.Ok();
    }

    public async Task<IvStockTransferOperationResult> PostAsync(
        IReadOnlyList<int> batchNos,
        CancellationToken cancellationToken = default)
    {
        var posting = await _posting.PostAsync(IvTrxTypes.StockTransfer, batchNos, cancellationToken);
        return IvStockTransferOperationResult.OkPosting(posting);
    }

    public async Task<IvStockTransferOperationResult> RollbackAsync(
        IReadOnlyList<int> batchNos,
        CancellationToken cancellationToken = default)
    {
        var posting = await _posting.RollbackAsync(IvTrxTypes.StockTransfer, batchNos, cancellationToken);
        return IvStockTransferOperationResult.OkPosting(posting);
    }

    private async Task<(string? ErrorMessage, List<ValidatedLine>? Lines)> ValidateLinesAsync(
        AppDbContext db,
        IReadOnlyList<IvStockTransferLineRequest>? lines,
        string companyCode,
        string branchCode,
        DateTime trxDate,
        IReadOnlyDictionary<short, string>? priorToLotNoByLine,
        CancellationToken cancellationToken)
    {
        if (lines is null || lines.Count == 0)
        {
            return ("Add at least one transfer line.", null);
        }

        if (lines.Count > short.MaxValue)
        {
            return ("Too many transfer lines.", null);
        }

        var validated = new List<ValidatedLine>();
        short lineNo = 1;
        foreach (var line in lines)
        {
            if (line is null)
            {
                return ($"Line {lineNo}: line data is required.", null);
            }

            var error = await ValidateLineAsync(
                db,
                line,
                companyCode,
                branchCode,
                trxDate,
                lineNo,
                priorToLotNoByLine,
                cancellationToken);
            if (error.ErrorMessage is not null)
            {
                return (error.ErrorMessage, null);
            }

            validated.Add(error.Line!);
            lineNo++;
        }

        var toLotKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in validated)
        {
            if (string.IsNullOrWhiteSpace(row.ToLotNo))
            {
                continue;
            }

            var key = $"{row.Item.ICode}|{row.ToLotNo}";
            if (!toLotKeys.Add(key))
            {
                return ($"Duplicate destination lot '{row.ToLotNo}' for item '{row.Item.ICode}'.", null);
            }
        }

        return (null, validated);
    }

    private static void AddDetails(
        IvTrxBatch batch,
        IReadOnlyList<ValidatedLine> validated,
        string companyCode,
        string branchCode,
        string? locationCode,
        int batchNo)
    {
        short trxLineNo = 1;
        foreach (var row in validated)
        {
            batch.Details.Add(new IvTrxBatchDetail
            {
                CompanyCode = companyCode,
                BranchCode = branchCode,
                BatchNo = batchNo,
                TrxLineNo = trxLineNo,
                TrxType = IvTrxTypes.StockTransfer,
                ICode = row.Item.ICode,
                IDesc = TruncateOptional(row.IDesc, 200),
                ProdCode = row.Item.ICode,
                ProdDesc = TruncateOptional(row.IDesc, 200),
                FromBalLocId = row.FromBalLocId,
                FrWarehouse = row.FrWarehouse,
                FrLocation = row.FrLocation,
                FrLotNo = row.FrLotNo,
                ToWarehouse = row.ToWarehouse,
                ToLocation = row.ToLocation,
                ToStdQty = IvQty.Round(row.Quantity),
                ToStdUom = row.Uom,
                ToLotNo = row.ToLotNo,
                FrStdQty = IvQty.Round(row.Quantity),
                FrStdUom = row.Uom,
                FromLotId = null,
                IStatus = row.IStatus,
                IClassCode = row.IClassCode,
                Cost = row.Cost,
                UnitPrice = IvQty.Round(row.UnitPrice),
                Remarks = row.Remarks,
                LocationCode = NullIfWhiteSpace(locationCode)
            });
            trxLineNo++;
        }
    }

    private async Task<(string? ErrorMessage, ValidatedLine? Line)> ValidateLineAsync(
        AppDbContext db,
        IvStockTransferLineRequest line,
        string companyCode,
        string branchCode,
        DateTime trxDate,
        short lineNo,
        IReadOnlyDictionary<short, string>? priorToLotNoByLine,
        CancellationToken cancellationToken)
    {
        var iCode = (line.ICode ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(iCode))
        {
            return ($"Line {lineNo}: item code is required.", null);
        }

        var item = await _stockMasters.GetByCodeAsync(db, companyCode, iCode, cancellationToken);
        if (item is null || !item.IsActive)
        {
            return ($"Line {lineNo}: item '{iCode}' was not found.", null);
        }

        if (!item.StockControl)
        {
            return ($"Line {lineNo}: item '{iCode}' is not stock-controlled and cannot be transferred.", null);
        }

        if (line.FromBalLocId <= 0)
        {
            return ($"Line {lineNo}: from balance location is required.", null);
        }

        var bal = await db.IvBalLocs
            .AsNoTracking()
            .FirstOrDefaultAsync(
                x => x.Id == line.FromBalLocId && x.CompanyCode == companyCode && x.BranchCode == branchCode,
                cancellationToken);

        if (bal is null)
        {
            return ($"Line {lineNo}: balance record was not found.", null);
        }

        if (!string.Equals(bal.ICode, iCode, StringComparison.OrdinalIgnoreCase))
        {
            return ($"Line {lineNo}: balance record does not belong to item '{iCode}'.", null);
        }

        if (bal.StdQty <= 0m
            && await ErpWeb.Core.StockLedger.StockReplayPhysicalAsOfReader.TryReadHistoricalAvailableQtyAsync(
                db, companyCode, branchCode, bal.Id, trxDate, cancellationToken) <= 0m)
        {
            return ($"Line {lineNo}: no stock available for item '{iCode}'.", null);
        }

        var frWarehouse = (line.FrWarehouse ?? string.Empty).Trim();
        var balWarehouse = (bal.WhCode ?? string.Empty).Trim();
        if (!string.Equals(frWarehouse, balWarehouse, StringComparison.OrdinalIgnoreCase))
        {
            return ($"Line {lineNo}: warehouse does not match the selected balance record.", null);
        }

        if (string.IsNullOrWhiteSpace(frWarehouse))
        {
            return ($"Line {lineNo}: warehouse is required.", null);
        }

        var warehouse = await _common.GetActiveWarehouseAsync(
            db, companyCode, branchCode, frWarehouse, cancellationToken);
        if (warehouse is null)
        {
            return ($"Line {lineNo}: warehouse '{frWarehouse}' was not found for this branch.", null);
        }

        if (SubconCustodyGuardService.IsCustodyWarehouseType(warehouse.WarehouseType))
        {
            return ($"Line {lineNo}: {SubconCustodyConstants.SourceCustodyBlocked}", null);
        }

        var frLocation = (line.FrLocation ?? string.Empty).Trim();
        var balLocation = (bal.LocCode ?? string.Empty).Trim();
        if (!string.Equals(frLocation, balLocation, StringComparison.OrdinalIgnoreCase))
        {
            return ($"Line {lineNo}: location does not match the selected balance record.", null);
        }

        var iStatus = string.IsNullOrWhiteSpace(line.IStatus)
            ? string.Empty
            : line.IStatus.Trim().ToUpperInvariant();
        var balStatus = (bal.IStatus ?? string.Empty).Trim().ToUpperInvariant();
        if (!string.Equals(iStatus, balStatus, StringComparison.OrdinalIgnoreCase))
        {
            return ($"Line {lineNo}: item status does not match the selected balance record.", null);
        }

        if (string.IsNullOrWhiteSpace(iStatus))
        {
            return ($"Line {lineNo}: item status is required.", null);
        }

        var statusRow = await _common.GetActiveStatusAsync(db, companyCode, iStatus, cancellationToken);
        if (statusRow is null)
        {
            return ($"Line {lineNo}: item status '{iStatus}' was not found.", null);
        }

        string frLotNo;
        string toLotNo;
        if (item.LotControl)
        {
            frLotNo = (line.FrLotNo ?? string.Empty).Trim();
            var balLotNo = (bal.LotNo ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(frLotNo) || string.IsNullOrWhiteSpace(balLotNo))
            {
                return ($"Line {lineNo}: source lot number is required for lot-controlled item '{iCode}'.", null);
            }

            if (!string.Equals(frLotNo, balLotNo, StringComparison.OrdinalIgnoreCase))
            {
                return ($"Line {lineNo}: source lot does not match the selected balance record.", null);
            }

            toLotNo = (line.ToLotNo ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(toLotNo))
            {
                return ($"Line {lineNo}: destination lot number is required.", null);
            }

            if (string.Equals(frLotNo, toLotNo, StringComparison.OrdinalIgnoreCase))
            {
                return ($"Line {lineNo}: destination lot must differ from source lot.", null);
            }

            var priorToLot = string.Empty;
            if (line.LineNo > 0 && priorToLotNoByLine is not null)
            {
                priorToLotNoByLine.TryGetValue(line.LineNo, out priorToLot);
                priorToLot ??= string.Empty;
            }
            else if (!string.IsNullOrWhiteSpace(line.OriginalToLotNo))
            {
                priorToLot = line.OriginalToLotNo.Trim();
            }

            var unchanged = !string.IsNullOrWhiteSpace(priorToLot)
                && string.Equals(priorToLot.Trim(), toLotNo, StringComparison.OrdinalIgnoreCase);
            if (!unchanged)
            {
                var lotExists = await db.IvLots.AsNoTracking().AnyAsync(
                    x => x.CompanyCode == companyCode
                         && x.ICode == iCode
                         && x.LotNo == toLotNo,
                    cancellationToken);
                if (lotExists)
                {
                    return ($"Line {lineNo}: destination lot '{toLotNo}' already exists for item '{iCode}'.", null);
                }
            }
        }
        else
        {
            frLotNo = (line.FrLotNo ?? string.Empty).Trim();
            var balLotNo = (bal.LotNo ?? string.Empty).Trim();
            if (!string.IsNullOrWhiteSpace(frLotNo) || !string.IsNullOrWhiteSpace(balLotNo))
            {
                return ($"Line {lineNo}: lot number is not allowed for non-lot-controlled item '{iCode}'.", null);
            }

            if (!string.IsNullOrWhiteSpace(line.ToLotNo))
            {
                return ($"Line {lineNo}: destination lot is not allowed for non-lot-controlled item '{iCode}'.", null);
            }

            frLotNo = string.Empty;
            toLotNo = string.Empty;
        }

        var uom = (bal.StdUom ?? item.StdUom ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(uom))
        {
            return ($"Line {lineNo}: UOM is required.", null);
        }

        var iClassCode = (item.IClassCode ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(iClassCode))
        {
            return ($"Line {lineNo}: item class is required.", null);
        }

        var classRow = await _common.GetActiveClassAsync(db, companyCode, iClassCode, cancellationToken);
        if (classRow is null)
        {
            return ($"Line {lineNo}: item class '{iClassCode}' was not found.", null);
        }

        if (line.Quantity <= 0)
        {
            return ($"Line {lineNo}: quantity must be greater than zero.", null);
        }

        var lineUom = (line.Uom ?? string.Empty).Trim();
        if (!string.IsNullOrWhiteSpace(lineUom)
            && !string.Equals(lineUom, uom, StringComparison.OrdinalIgnoreCase))
        {
            return ($"Line {lineNo}: UOM must match the source balance UOM '{uom}'.", null);
        }

        var toWarehouse = (line.ToWarehouse ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(toWarehouse))
        {
            return ($"Line {lineNo}: destination warehouse is required.", null);
        }

        var toWhRow = await _common.GetActiveWarehouseAsync(
            db, companyCode, branchCode, toWarehouse, cancellationToken);
        if (toWhRow is null)
        {
            return ($"Line {lineNo}: destination warehouse '{toWarehouse}' was not found for this branch.", null);
        }

        if (SubconCustodyGuardService.IsCustodyWarehouseType(toWhRow.WarehouseType))
        {
            return ($"Line {lineNo}: {SubconCustodyConstants.DestinationCustodyBlocked}", null);
        }

        var toLocation = (line.ToLocation ?? string.Empty).Trim();
        var locationValidation = await IvInventoryLocationValidation.ValidateDestinationAsync(
            db,
            _common,
            companyCode,
            branchCode,
            toWarehouse,
            toLocation,
            $"Line {lineNo}",
            "destination location",
            cancellationToken);
        if (locationValidation.Error is not null)
        {
            return (locationValidation.Error, null);
        }

        toLocation = locationValidation.Location;

        var fromSlice = IvStockSliceKey.Create(
            companyCode, branchCode, iCode, frWarehouse, frLocation, frLotNo, iStatus);
        var toSlice = IvStockSliceKey.Create(
            companyCode, branchCode, iCode, toWarehouse, toLocation, toLotNo, iStatus);
        if (fromSlice.Equals(toSlice))
        {
            return ($"Line {lineNo}: source and destination stock slice must be different.", null);
        }

        // Outbound valuation is determined by InventoryValuationService.
        // This field is retained only for backward-compatible operational display.
        var unitPrice = bal.UnitPrice ?? 0m;

        var desc = string.IsNullOrWhiteSpace(line.IDesc) ? item.IDesc : line.IDesc.Trim();

        return (null, new ValidatedLine(
            item,
            desc,
            line.FromBalLocId,
            frWarehouse,
            frLocation,
            frLotNo,
            toWarehouse,
            toLocation,
            toLotNo,
            line.Quantity,
            uom,
            iStatus,
            iClassCode,
            bal.Cost,
            unitPrice,
            TruncateOptional(line.Remarks, 250)));
    }

    private static string? NormalizeRefNo(string? refNo, int batchNo)
    {
        var value = (refNo ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(value) ||
            string.Equals(value, "AUTO", StringComparison.OrdinalIgnoreCase))
        {
            value = batchNo.ToString();
        }

        return TruncateOptional(value, 50);
    }

    private UserContext ValidateUserContext()
    {
        var scope = _tenant.TryBranchScope();
        if (scope is null)
        {
            return UserContext.Fail("Invalid company or branch context.");
        }

        return UserContext.Ok(scope.CompanyCode, scope.BranchCode, scope.LocationCode, scope.UserId);
    }

    private UserContext ValidateWriteContext()
    {
        var scope = _tenant.TryWriteScope();
        if (scope is null)
        {
            return UserContext.Fail("Invalid company, branch, or location context.");
        }

        return UserContext.Ok(scope.CompanyCode, scope.BranchCode!, scope.LocationCode!, scope.UserId);
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

    private static string? TruncateOptional(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }

    private static string? NullIfWhiteSpace(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private sealed record ValidatedLine(
        IvStockMaster Item,
        string? IDesc,
        int FromBalLocId,
        string FrWarehouse,
        string FrLocation,
        string FrLotNo,
        string ToWarehouse,
        string ToLocation,
        string ToLotNo,
        decimal Quantity,
        string Uom,
        string IStatus,
        string IClassCode,
        decimal? Cost,
        decimal UnitPrice,
        string? Remarks);

    private readonly record struct UserContext(
        string? CompanyCode,
        string? BranchCode,
        string? LocationCode,
        string? UserId,
        string? Error)
    {
        public static UserContext Ok(string companyCode, string branchCode, string? locationCode, string userId) =>
            new(companyCode, branchCode, locationCode, userId, null);

        public static UserContext Fail(string error) =>
            new(null, null, null, null, error);
    }
}
