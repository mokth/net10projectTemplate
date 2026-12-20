using ErpWeb.Core.Menus;
using ErpWeb.Core.Numbering;
using ErpWeb.Core.Sales;
using ErpWeb.Core.Services;
using ErpWeb.Core.StockLedger;
using ErpWeb.Core.Transactions;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Repositories.Inventory;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ErpWeb.Core.Inventory;

public sealed class IvStockReturnService : IIvStockReturnService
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
    private readonly ILogger<IvStockReturnService> _logger;

    public IvStockReturnService(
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
        ILogger<IvStockReturnService> logger)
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

    public async Task<IvStockReturnOperationResult> PeekNextBatchNoAsync(
        CancellationToken cancellationToken = default)
    {
        var context = ValidateUserContext();
        if (context.Error is not null)
        {
            return IvStockReturnOperationResult.Fail(context.Error);
        }

        if (!await _accessRights.CanAsync(MenuCodes.InventoryStockReturn, PermissionCodes.Access, cancellationToken))
        {
            return IvStockReturnOperationResult.Fail("Not authorized.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var peek = await _runningNumbers.PeekNextAsync(db, context.CompanyCode!, RunningNumberKeys.IvBatch, cancellationToken);
        return IvStockReturnOperationResult.OkPeek(peek);
    }

    public async Task<IvStockReturnOperationResult> GetLookupsAsync(
        CancellationToken cancellationToken = default)
    {
        var context = ValidateUserContext();
        if (context.Error is not null)
        {
            return IvStockReturnOperationResult.Fail(context.Error);
        }

        if (!await _accessRights.CanAsync(MenuCodes.InventoryStockReturn, PermissionCodes.Access, cancellationToken))
        {
            return IvStockReturnOperationResult.Fail("Not authorized.");
        }

        var items = await _stockMasters.ListActiveForLookupAsync(context.CompanyCode!, cancellationToken);
        var warehouses = await _common.ListActiveWarehousesAsync(
            context.CompanyCode!,
            context.BranchCode!,
            cancellationToken);

        return IvStockReturnOperationResult.OkLookups(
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

    public async Task<IvStockReturnOperationResult> SearchAsync(
        IvStockReturnListQuery? query,
        CancellationToken cancellationToken = default)
    {
        var context = ValidateUserContext();
        if (context.Error is not null)
        {
            return IvStockReturnOperationResult.Fail(context.Error);
        }

        if (!await _accessRights.CanAsync(MenuCodes.InventoryStockReturn, PermissionCodes.Access, cancellationToken))
        {
            return IvStockReturnOperationResult.Fail("Not authorized.");
        }

        query ??= new IvStockReturnListQuery();
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var args = new IvTrxBatchSearchArgs(
            TrxType: IvTrxTypes.CustomerReturn,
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

        return IvStockReturnOperationResult.OkList(new IvStockReturnListPage
        {
            Rows = rows.Select(x => new IvStockReturnListRow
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

    public async Task<IvStockReturnOperationResult> GetAsync(
        int batchNo,
        CancellationToken cancellationToken = default)
    {
        var context = ValidateUserContext();
        if (context.Error is not null)
        {
            return IvStockReturnOperationResult.Fail(context.Error);
        }

        if (!await _accessRights.CanAsync(MenuCodes.InventoryStockReturn, PermissionCodes.Access, cancellationToken))
        {
            return IvStockReturnOperationResult.Fail("Not authorized.");
        }

        if (batchNo <= 0)
        {
            return IvStockReturnOperationResult.Fail("Batch number is required.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var batch = await _transactions.GetByBatchNoAsync(
            db,
            context.CompanyCode!,
            context.BranchCode!,
            batchNo,
            cancellationToken);

        if (batch is null
            || !string.Equals(batch.TrxType, IvTrxTypes.CustomerReturn, StringComparison.OrdinalIgnoreCase))
        {
            return IvStockReturnOperationResult.Fail("Stock return was not found.");
        }

        var itemCodes = batch.Details
            .Select(d => (d.ICode ?? string.Empty).Trim())
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var lotControlByCode = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var code in itemCodes)
        {
            var item = await _stockMasters.GetByCodeAsync(db, context.CompanyCode!, code, cancellationToken);
            lotControlByCode[code] = item?.LotControl ?? false;
        }

        var lines = batch.Details
            .OrderBy(d => d.TrxLineNo)
            .Select(d =>
            {
                var code = (d.ICode ?? string.Empty).Trim();
                lotControlByCode.TryGetValue(code, out var lotControl);
                var (reason, remarks) = ParseStoredRemarks(d.Remarks);
                return new IvStockReturnLineDto
                {
                    LineNo = d.TrxLineNo,
                    ICode = code,
                    IDesc = d.IDesc,
                    SourceInvNo = d.InvNo ?? string.Empty,
                    SourceInvoiceLine = d.SoLineNo ?? 0,
                    ToWarehouse = d.ToWarehouse ?? string.Empty,
                    ToLocation = d.ToLocation,
                    ToLotNo = d.ToLotNo,
                    Quantity = d.ToStdQty ?? 0m,
                    Uom = d.ToStdUom,
                    IClassCode = d.IClassCode,
                    IStatus = string.IsNullOrWhiteSpace(d.IStatus) ? IvItemStatuses.Active : d.IStatus,
                    UnitPrice = d.UnitPrice ?? 0m,
                    ExpiryDate = d.ExpiryDate,
                    Reason = reason,
                    Remarks = remarks,
                    LotControl = lotControl
                };
            })
            .ToList();

        return IvStockReturnOperationResult.OkDocument(new IvStockReturnDocument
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

    public async Task<IvStockReturnOperationResult> SaveNewAsync(
        IvStockReturnSaveRequest? request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            return IvStockReturnOperationResult.Fail("Save request is required.");
        }

        if (ValidateRefNo(request.RefNo) is string refNoError)
        {
            return IvStockReturnOperationResult.Fail(refNoError);
        }

        var context = ValidateWriteContext();
        if (context.Error is not null)
        {
            return IvStockReturnOperationResult.Fail(context.Error);
        }

        if (!await _accessRights.CanAsync(MenuCodes.InventoryStockReturn, PermissionCodes.Add, cancellationToken))
        {
            return IvStockReturnOperationResult.Fail("Not authorized.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        // Serialize draft save with posting and month close before reading the
        // period state; close checks for NEW batches under this same branch lock.
        await new BranchStockTransactionLock().AcquireAsync(
            db, context.CompanyCode!, context.BranchCode!, cancellationToken);

        var trxDate = IvStockMovementRules.ResolveDraftMovementDate(request.TrxDate, _dates.Today);

        var validatedResult = await ValidateLinesAsync(
            db,
            request.Lines,
            context.CompanyCode!,
            context.BranchCode!,
            excludeBatchNo: 0,
            trxDate,
            cancellationToken);
        if (validatedResult.ErrorMessage is not null)
        {
            return IvStockReturnOperationResult.Fail(validatedResult.ErrorMessage);
        }

        var batchNo = await _runningNumbers.GetNextAsync(
            db,
            context.CompanyCode!,
            RunningNumberKeys.IvBatch,
            cancellationToken);

        var now = DateTime.UtcNow;
        var userId = Truncate(context.UserId!, 10);
        var refNo = NormalizeRefNo(request.RefNo, batchNo);

        if (await IvPeriodCloseGuard.EnsureOpenAsync(db, context.CompanyCode!, context.BranchCode!, trxDate, cancellationToken) is string periodGuard)
        {
            return IvStockReturnOperationResult.Fail(periodGuard);
        }

        var batch = new IvTrxBatch
        {
            CompanyCode = context.CompanyCode!,
            BranchCode = context.BranchCode!,
            BatchNo = batchNo,
            TrxDtTime = trxDate,
            TrxType = IvTrxTypes.CustomerReturn,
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
            "Stock return saved. UserId={UserId} CompanyCode={CompanyCode} BranchCode={BranchCode} BatchNo={BatchNo} Lines={LineCount}",
            context.UserId,
            context.CompanyCode,
            context.BranchCode,
            batchNo,
            batch.Details.Count);

        return IvStockReturnOperationResult.OkSaved(batch.Id, batchNo);
    }

    public async Task<IvStockReturnOperationResult> UpdateAsync(
        int batchNo,
        IvStockReturnSaveRequest? request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            return IvStockReturnOperationResult.Fail("Save request is required.");
        }

        if (ValidateRefNo(request.RefNo) is string refNoError)
        {
            return IvStockReturnOperationResult.Fail(refNoError);
        }

        if (batchNo <= 0)
        {
            return IvStockReturnOperationResult.Fail("Batch number is required.");
        }

        var context = ValidateWriteContext();
        if (context.Error is not null)
        {
            return IvStockReturnOperationResult.Fail(context.Error);
        }

        if (!await _accessRights.CanAsync(MenuCodes.InventoryStockReturn, PermissionCodes.Edit, cancellationToken))
        {
            return IvStockReturnOperationResult.Fail("Not authorized.");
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
            || !string.Equals(batch.TrxType, IvTrxTypes.CustomerReturn, StringComparison.OrdinalIgnoreCase))
        {
            return IvStockReturnOperationResult.Fail("Stock return was not found.");
        }

        if (batch.DeletedAtUtc is not null)
        {
            return IvStockReturnOperationResult.Fail(
                TransactionLifecycleGuard.ArchivedError(batch.DeletedAtUtc, "This stock return")!);
        }

        if (!string.Equals(batch.BatchStatus, IvBatchStatuses.New, StringComparison.OrdinalIgnoreCase))
        {
            return IvStockReturnOperationResult.Fail("Only NEW stock returns can be edited.");
        }

        var existingDetails = await _postingRepo.LoadDetailsForBatchAsync(db, batch.Id, cancellationToken);
        var trxDate = IvStockMovementRules.ResolveDraftMovementDate(request.TrxDate, _dates.Today);

        var validatedResult = await ValidateLinesAsync(
            db,
            request.Lines,
            context.CompanyCode!,
            context.BranchCode!,
            batch.BatchNo,
            trxDate,
            cancellationToken);
        if (validatedResult.ErrorMessage is not null)
        {
            return IvStockReturnOperationResult.Fail(validatedResult.ErrorMessage);
        }

        var now = DateTime.UtcNow;
        var userId = Truncate(context.UserId!, 10);
        if (await IvPeriodCloseGuard.EnsureOpenAsync(db, context.CompanyCode!, context.BranchCode!, trxDate, cancellationToken) is string periodGuard)
        {
            return IvStockReturnOperationResult.Fail(periodGuard);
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
            return IvStockReturnOperationResult.Fail(
                TransactionLifecycleGuard.ArchivedError(batch.DeletedAtUtc, "This stock return")!);
        }

        if (!string.Equals(batch.BatchStatus, IvBatchStatuses.New, StringComparison.OrdinalIgnoreCase))
        {
            return IvStockReturnOperationResult.Fail("Only NEW stock returns can be edited.");
        }

        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        _logger.LogInformation(
            "Stock return updated. UserId={UserId} CompanyCode={CompanyCode} BranchCode={BranchCode} BatchNo={BatchNo} Lines={LineCount}",
            context.UserId,
            context.CompanyCode,
            context.BranchCode,
            batch.BatchNo,
            batch.Details.Count);

        return IvStockReturnOperationResult.OkSaved(batch.Id, batch.BatchNo);
    }

    public async Task<IvStockReturnOperationResult> DeleteAsync(
        IReadOnlyList<int>? batchNos,
        CancellationToken cancellationToken = default)
    {
        var context = ValidateWriteContext();
        if (context.Error is not null)
        {
            return IvStockReturnOperationResult.Fail(context.Error);
        }

        if (!await _accessRights.CanAsync(MenuCodes.InventoryStockReturn, PermissionCodes.Delete, cancellationToken))
        {
            return IvStockReturnOperationResult.Fail("Not authorized.");
        }

        var nos = (batchNos ?? Array.Empty<int>())
            .Where(n => n > 0)
            .Distinct()
            .ToList();

        if (nos.Count == 0)
        {
            return IvStockReturnOperationResult.Fail("Select at least one stock return.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        await new BranchStockTransactionLock().AcquireAsync(
            db, context.CompanyCode!, context.BranchCode!, cancellationToken);

        foreach (var batchNo in nos)
        {
            var batch = await _postingRepo.LockBatchForUpdateAsync(
                db,
                context.CompanyCode!,
                context.BranchCode!,
                batchNo,
                cancellationToken);

            if (batch is null
                || !string.Equals(batch.TrxType, IvTrxTypes.CustomerReturn, StringComparison.OrdinalIgnoreCase))
            {
                return IvStockReturnOperationResult.Fail($"Stock return {batchNo} was not found.");
            }

            if (batch.DeletedAtUtc is not null)
                continue;

            var deleteError = await TransactionDeleteApplicator.ApplyInventoryBatchAsync(
                db, batch, TransactionDeleteOwnerTypes.InventoryBatch, context.UserId, null, cancellationToken);
            if (deleteError is not null)
                return IvStockReturnOperationResult.Fail($"Stock return {batchNo}: {deleteError}");

            await db.SaveChangesAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);

        _logger.LogInformation(
            "Stock return(s) deleted. UserId={UserId} CompanyCode={CompanyCode} BranchCode={BranchCode} Count={Count}",
            context.UserId,
            context.CompanyCode,
            context.BranchCode,
            nos.Count);

        return IvStockReturnOperationResult.Ok();
    }

    public async Task<IvStockReturnOperationResult> PostAsync(
        IReadOnlyList<int> batchNos,
        CancellationToken cancellationToken = default)
    {
        var posting = await _posting.PostAsync(IvTrxTypes.CustomerReturn, batchNos, cancellationToken);
        return IvStockReturnOperationResult.OkPosting(posting);
    }

    public async Task<IvStockReturnOperationResult> RollbackAsync(
        IReadOnlyList<int> batchNos,
        CancellationToken cancellationToken = default)
    {
        var posting = await _posting.RollbackAsync(IvTrxTypes.CustomerReturn, batchNos, cancellationToken);
        return IvStockReturnOperationResult.OkPosting(posting);
    }

    public async Task<IvStockReturnOperationResult> SearchSourceInvoicesAsync(
        string? searchText,
        int take = 50,
        CancellationToken cancellationToken = default)
    {
        var context = ValidateUserContext();
        if (context.Error is not null)
        {
            return IvStockReturnOperationResult.Fail(context.Error);
        }

        take = Math.Clamp(take, 1, 50);
        var term = (searchText ?? string.Empty).Trim();
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var query = db.SaInvoices.AsNoTracking()
            .Where(x => x.CompanyCode == context.CompanyCode
                        && x.BranchCode == context.BranchCode
                        && x.Status == SaInvoiceStatuses.Posted);
        if (term.Length > 0)
        {
            query = query.Where(x => x.InvNo.Contains(term)
                                     || (x.CustCode != null && x.CustCode.Contains(term))
                                     || (x.CustName != null && x.CustName.Contains(term)));
        }

        var rows = await query
            .OrderByDescending(x => x.InvDate)
            .ThenByDescending(x => x.InvNo)
            .Take(take)
            .Select(x => new IvStockReturnInvoiceLookupRow
            {
                InvNo = x.InvNo,
                InvDate = x.InvDate,
                CustCode = x.CustCode,
                CustName = x.CustName
            })
            .ToListAsync(cancellationToken);
        return IvStockReturnOperationResult.OkInvoices(rows);
    }

    public async Task<IvStockReturnOperationResult> GetSourceInvoiceLinesAsync(
        string invNo,
        CancellationToken cancellationToken = default)
    {
        var context = ValidateUserContext();
        if (context.Error is not null)
        {
            return IvStockReturnOperationResult.Fail(context.Error);
        }

        var invoiceNo = (invNo ?? string.Empty).Trim();
        if (invoiceNo.Length == 0)
        {
            return IvStockReturnOperationResult.Fail(
                "Select the original posted invoice and invoice line before saving this stock return.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var posted = await db.SaInvoices.AsNoTracking()
            .AnyAsync(x => x.CompanyCode == context.CompanyCode
                           && x.BranchCode == context.BranchCode
                           && x.InvNo == invoiceNo
                           && x.Status == SaInvoiceStatuses.Posted,
                cancellationToken);
        if (!posted)
        {
            return IvStockReturnOperationResult.Fail($"Posted invoice '{invoiceNo}' was not found.");
        }

        var lines = await db.SaInvoiceDetails.AsNoTracking()
            .Where(x => x.CompanyCode == context.CompanyCode
                        && x.BranchCode == context.BranchCode
                        && x.InvNo == invoiceNo
                        && x.StockControl
                        && x.Line > 0
                        && x.Line <= short.MaxValue)
            .OrderBy(x => x.Line)
            .Select(x => new IvStockReturnInvoiceLineLookupRow
            {
                InvoiceLine = (short)x.Line,
                ICode = x.ICode ?? string.Empty,
                IDesc = x.IDesc,
                Qty = x.Qty,
                StdQty = x.StdQty,
                StdUom = x.StdUom,
                StockControl = x.StockControl,
                DoNo = x.DoNo,
                DoLine = x.DoLine
            })
            .ToListAsync(cancellationToken);
        return IvStockReturnOperationResult.OkInvoiceLines(lines);
    }

    private async Task<(string? ErrorMessage, List<ValidatedLine>? Lines)> ValidateLinesAsync(
        AppDbContext db,
        IReadOnlyList<IvStockReturnLineRequest>? lines,
        string companyCode,
        string branchCode,
        int excludeBatchNo,
        DateTime trxDate,
        CancellationToken cancellationToken)
    {
        if (lines is null || lines.Count == 0)
        {
            return ("Add at least one return line.", null);
        }

        if (lines.Count > short.MaxValue)
        {
            return ("Too many return lines.", null);
        }

        var validated = new List<ValidatedLine>();
        var claimed = new Dictionary<(string InvNo, short Line), decimal>();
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
                lineNo,
                excludeBatchNo,
                claimed,
                trxDate,
                cancellationToken);
            if (error.ErrorMessage is not null)
            {
                return (error.ErrorMessage, null);
            }

            validated.Add(error.Line!);
            lineNo++;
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
                TrxType = IvTrxTypes.CustomerReturn,
                ICode = row.Item.ICode,
                IDesc = TruncateOptional(row.IDesc, 200),
                ProdCode = row.Item.ICode,
                ProdDesc = TruncateOptional(row.IDesc, 200),
                ToWarehouse = row.ToWarehouse,
                ToLocation = row.ToLocation,
                ToLotNo = row.ToLotNo,
                ToStdQty = IvQty.Round(row.Quantity),
                ToStdUom = row.Uom,
                IStatus = row.IStatus,
                IClassCode = row.IClassCode,
                ExpiryDate = row.ExpiryDate,
                UnitPrice = 0m,
                Remarks = row.Remarks,
                InvNo = row.SourceInvNo,
                SoLineNo = row.SourceInvoiceLine,
                LocationCode = NullIfWhiteSpace(locationCode)
            });
            trxLineNo++;
        }
    }

    private async Task<(string? ErrorMessage, ValidatedLine? Line)> ValidateLineAsync(
        AppDbContext db,
        IvStockReturnLineRequest line,
        string companyCode,
        string branchCode,
        short lineNo,
        int excludeBatchNo,
        Dictionary<(string InvNo, short Line), decimal> claimed,
        DateTime trxDate,
        CancellationToken cancellationToken)
    {
        var sourceInvNo = (line.SourceInvNo ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(sourceInvNo) || line.SourceInvoiceLine <= 0)
        {
            return ("Select the original posted invoice and invoice line before saving this stock return.", null);
        }

        var invoiceStatus = await db.SaInvoices.AsNoTracking()
            .Where(x => x.CompanyCode == companyCode && x.BranchCode == branchCode && x.InvNo == sourceInvNo)
            .Select(x => x.Status)
            .FirstOrDefaultAsync(cancellationToken);
        if (invoiceStatus is null)
        {
            return ($"Line {lineNo}: source invoice '{sourceInvNo}' was not found.", null);
        }

        if (!string.Equals(invoiceStatus, SaInvoiceStatuses.Posted, StringComparison.OrdinalIgnoreCase))
        {
            return ($"Line {lineNo}: source invoice '{sourceInvNo}' must be posted.", null);
        }

        var sourceLine = await db.SaInvoiceDetails.AsNoTracking()
            .Where(x => x.CompanyCode == companyCode
                        && x.BranchCode == branchCode
                        && x.InvNo == sourceInvNo
                        && x.Line == line.SourceInvoiceLine)
            .Select(x => new { x.ICode, x.IDesc, x.StockControl, x.StdQty })
            .FirstOrDefaultAsync(cancellationToken);
        if (sourceLine is null)
        {
            return ($"Line {lineNo}: source invoice line {line.SourceInvoiceLine} was not found.", null);
        }

        if (!sourceLine.StockControl)
        {
            return ($"Line {lineNo}: source invoice line {line.SourceInvoiceLine} is not stock controlled.", null);
        }

        var iCode = (sourceLine.ICode ?? string.Empty).Trim();
        var requestedCode = (line.ICode ?? string.Empty).Trim();
        if (!string.Equals(requestedCode, iCode, StringComparison.OrdinalIgnoreCase))
        {
            return ($"Line {lineNo}: item '{requestedCode}' does not match source invoice line item '{iCode}'.", null);
        }

        var item = await _stockMasters.GetByCodeAsync(db, companyCode, iCode, cancellationToken);
        if (item is null || !item.IsActive)
        {
            return ($"Line {lineNo}: item '{iCode}' was not found.", null);
        }

        var toWarehouse = (line.ToWarehouse ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(toWarehouse))
        {
            return ($"Line {lineNo}: warehouse is required.", null);
        }

        var warehouse = await _common.GetActiveWarehouseAsync(
            db, companyCode, branchCode, toWarehouse, cancellationToken);
        if (warehouse is null)
        {
            return ($"Line {lineNo}: warehouse '{toWarehouse}' was not found for this branch.", null);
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
            "location",
            cancellationToken);
        if (locationValidation.Error is not null)
        {
            return (locationValidation.Error, null);
        }

        toLocation = locationValidation.Location;

        if (toLocation.Length > 10)
        {
            return ($"Line {lineNo}: location must be at most 10 characters.", null);
        }

        var uom = (item.StdUom ?? string.Empty).Trim();

        if (string.IsNullOrWhiteSpace(uom))
        {
            return ($"Line {lineNo}: UOM is required.", null);
        }

        var uomRow = await _common.GetActiveUomAsync(db, companyCode, uom, cancellationToken);
        if (uomRow is null)
        {
            return ($"Line {lineNo}: UOM '{uom}' was not found.", null);
        }

        if (uom.Length > 10)
        {
            uom = uom[..10];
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

        var iStatus = string.IsNullOrWhiteSpace(line.IStatus)
            ? string.Empty
            : line.IStatus.Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(iStatus))
        {
            return ($"Line {lineNo}: item status is required.", null);
        }

        if (iStatus.Length > 10)
        {
            return ($"Line {lineNo}: item status must be at most 10 characters.", null);
        }

        var statusRow = await _common.GetActiveStatusAsync(db, companyCode, iStatus, cancellationToken);
        if (statusRow is null)
        {
            return ($"Line {lineNo}: item status '{iStatus}' was not found.", null);
        }

        if (line.Quantity <= 0)
        {
            return ($"Line {lineNo}: quantity must be greater than zero.", null);
        }

        var sourceKey = (sourceInvNo, line.SourceInvoiceLine);
        claimed.TryGetValue(sourceKey, out var claimedQty);
        var alreadyReturned = await ReturnedQtyAsync(
            db, companyCode, branchCode, sourceInvNo, line.SourceInvoiceLine, excludeBatchNo, cancellationToken);
        if (alreadyReturned + claimedQty + line.Quantity > sourceLine.StdQty)
        {
            return ($"Line {lineNo}: return quantity exceeds the remaining quantity on invoice {sourceInvNo} line {line.SourceInvoiceLine}.", null);
        }

        claimed[sourceKey] = claimedQty + line.Quantity;

        var lot = (line.ToLotNo ?? string.Empty).Trim();
        DateTime? expiry = line.ExpiryDate?.Date;
        string toLotNo;

        if (item.LotControl)
        {
            if (string.IsNullOrWhiteSpace(lot))
            {
                return ($"Line {lineNo}: lot number is required for lot-controlled item '{item.ICode}'.", null);
            }

            if (lot.Length > 50)
            {
                return ($"Line {lineNo}: lot number must be at most 50 characters.", null);
            }

            if (expiry is null)
            {
                return ($"Line {lineNo}: expiry date is required for lot-controlled item '{item.ICode}'.", null);
            }

            if (expiry.Value.Date < trxDate.Date)
            {
                return ($"Line {lineNo}: expiry date cannot be earlier than the transaction date.", null);
            }

            toLotNo = lot;
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(lot))
            {
                return ($"Line {lineNo}: lot number is not allowed for non-lot-controlled item '{item.ICode}'.", null);
            }

            if (line.ExpiryDate is not null)
            {
                return ($"Line {lineNo}: expiry date is not allowed for non-lot-controlled item '{item.ICode}'.", null);
            }

            toLotNo = string.Empty;
            expiry = null;
        }

        var desc = string.IsNullOrWhiteSpace(sourceLine.IDesc) ? item.IDesc : sourceLine.IDesc.Trim();

        var reasonError = ValidateReasonCode(line.Reason, lineNo);
        if (reasonError is not null)
        {
            return (reasonError, null);
        }

        var canonicalReason = NormalizeReasonCode(line.Reason)!;
        var remarks = CombineRemarks(canonicalReason, line.Remarks);

        return (null, new ValidatedLine(
            item,
            desc,
            sourceInvNo,
            line.SourceInvoiceLine,
            toWarehouse,
            toLocation,
            toLotNo,
            line.Quantity,
            uom,
            iStatus,
            iClassCode,
            expiry,
            remarks));
    }

    private static async Task<decimal> ReturnedQtyAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        string invNo,
        short invoiceLine,
        int excludeBatchNo,
        CancellationToken cancellationToken)
    {
        var batchNos = await db.IvTrxBatches.AsNoTracking()
            .Where(x => x.CompanyCode == companyCode
                        && x.BranchCode == branchCode
                        && x.TrxType == IvTrxTypes.CustomerReturn
                        && x.DeletedAtUtc == null
                        && x.BatchNo != excludeBatchNo
                        && (x.BatchStatus == IvBatchStatuses.New || x.BatchStatus == IvBatchStatuses.Posted))
            .Select(x => x.BatchNo)
            .ToListAsync(cancellationToken);
        if (batchNos.Count == 0)
        {
            return 0m;
        }

        return await db.IvTrxBatchDetails.AsNoTracking()
            .Where(x => x.CompanyCode == companyCode
                        && x.BranchCode == branchCode
                        && batchNos.Contains(x.BatchNo)
                        && x.InvNo == invNo
                        && x.SoLineNo == invoiceLine)
            .SumAsync(x => (decimal?)x.ToStdQty, cancellationToken) ?? 0m;
    }

    private static string? ValidateReasonCode(string? reason, short lineNo)
    {
        var rsn = reason?.Trim();
        if (string.IsNullOrEmpty(rsn))
        {
            return $"Line {lineNo}: reason is required.";
        }

        if (NormalizeReasonCode(rsn) is null)
        {
            return $"Line {lineNo}: reason '{rsn}' is not valid.";
        }

        return null;
    }

    private static string? NormalizeReasonCode(string? reason)
    {
        var rsn = reason?.Trim();
        if (string.IsNullOrEmpty(rsn))
        {
            return null;
        }

        return IvReturnReasons.All.FirstOrDefault(c =>
            string.Equals(c, rsn, StringComparison.OrdinalIgnoreCase));
    }

    internal static (string? Reason, string? Remarks) ParseStoredRemarks(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored))
        {
            return (null, null);
        }

        foreach (var code in IvReturnReasons.All)
        {
            if (string.Equals(stored, code, StringComparison.Ordinal))
            {
                return (code, null);
            }

            var prefix = $"{code}: ";
            if (stored.StartsWith(prefix, StringComparison.Ordinal))
            {
                var remainder = stored[prefix.Length..];
                return (code, string.IsNullOrEmpty(remainder) ? null : remainder);
            }
        }

        return (null, stored);
    }

    private static string? CombineRemarks(string? reason, string? remarks)
    {
        var rsn = reason?.Trim();
        var rem = remarks?.Trim();
        if (string.IsNullOrEmpty(rsn))
        {
            return TruncateOptional(rem, 250);
        }

        if (string.IsNullOrEmpty(rem))
        {
            return TruncateOptional(rsn, 250);
        }

        return TruncateOptional($"{rsn}: {rem}", 250);
    }

    private const int MaxRefNoLength = 20;

    private static string? ValidateRefNo(string? refNo)
    {
        var value = (refNo ?? string.Empty).Trim();
        return value.Length > MaxRefNoLength
            ? $"Ref No must be at most {MaxRefNoLength} characters."
            : null;
    }

    private static string? NormalizeRefNo(string? refNo, int batchNo)
    {
        var value = (refNo ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(value) ||
            string.Equals(value, "AUTO", StringComparison.OrdinalIgnoreCase))
        {
            value = batchNo.ToString();
        }

        return TruncateOptional(value, MaxRefNoLength);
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
        string SourceInvNo,
        short SourceInvoiceLine,
        string ToWarehouse,
        string ToLocation,
        string ToLotNo,
        decimal Quantity,
        string Uom,
        string IStatus,
        string IClassCode,
        DateTime? ExpiryDate,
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
