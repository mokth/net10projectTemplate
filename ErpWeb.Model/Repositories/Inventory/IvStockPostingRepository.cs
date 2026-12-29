using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Inventory;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Model.Repositories.Inventory;

public interface IIvStockPostingRepository
{
    Task<IvTrxBatch?> LockBatchForUpdateAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        int batchNo,
        CancellationToken cancellationToken = default);

    Task<IvTrxBatch?> LockSpBatchByRefAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        string documentNo,
        CancellationToken cancellationToken = default);

    Task<IvTrxBatch?> LockBatchByTrxTypeAndRefAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        string trxType,
        string refNo,
        CancellationToken cancellationToken = default);

    [Obsolete("Use LockSpBatchByRefAsync.")]
    Task<IvTrxBatch?> LockSpBatchByInvoiceRefAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        string invNo,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<IvTrxBatchDetail>> LoadDetailsForBatchAsync(
        AppDbContext db,
        int batchId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyDictionary<string, IvStockMaster>> LockStockMastersAsync(
        AppDbContext db,
        string companyCode,
        IEnumerable<string> iCodes,
        CancellationToken cancellationToken = default);

    IReadOnlyList<IvStockSliceKey> GetOrderedStockSlices(IEnumerable<IvStockSliceKey> slices);

    Task<IReadOnlyDictionary<IvStockSliceKey, IvBalLoc>> LockBalanceSlicesAsync(
        AppDbContext db,
        IReadOnlyList<IvStockSliceKey> orderedSlices,
        CancellationToken cancellationToken = default);

    Task<IvLot> FindOrCreateLotAsync(
        AppDbContext db,
        string companyCode,
        string iCode,
        string lotNo,
        string? sourceType,
        string? sourceDocNo,
        DateTime? receiptDate,
        DateTime? expiryDate,
        string? userId,
        string? supplierCode = null,
        CancellationToken cancellationToken = default);

    Task<IvBalLoc> FindOrCreateBalLocAsync(
        AppDbContext db,
        IvStockSliceKey slice,
        int? lotId,
        string? stdUom,
        string? userId,
        DateTime? transDate,
        string? locationCode,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<IvTrxHistory>> LoadHistoryForBatchAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        int batchNo,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<IvTrxHistory>> LoadHistoryGenerationAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        int batchNo,
        int documentRevision,
        long? stockPostingId,
        CancellationToken cancellationToken = default);

    Task<bool> HistoryExistsForBatchAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        int batchNo,
        CancellationToken cancellationToken = default);

    void AddHistory(AppDbContext db, IvTrxHistory history);

    void RemoveHistory(AppDbContext db, IEnumerable<IvTrxHistory> rows);

    Task<IvBalLocLockResult?> LockBalLocByIdForTenantAsync(
        AppDbContext db,
        int id,
        string companyCode,
        string branchCode,
        CancellationToken cancellationToken = default);

    Task<int> DecreaseBalLocQtyAsync(
        AppDbContext db,
        int id,
        string companyCode,
        string branchCode,
        decimal qty,
        DateTime? transDate,
        CancellationToken cancellationToken = default);

    Task<int> IncreaseBalLocQtyAsync(
        AppDbContext db,
        int id,
        string companyCode,
        string branchCode,
        decimal qty,
        DateTime? transDate,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// NEW POST (INV-04): posted history on the BalLoc with TrxDtTime.Date after documentDate.Date.
    /// Same-day history is not returned.
    /// </summary>
    Task<IReadOnlyList<IvLaterMovementHit>> FindLaterDayMovementsAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        IReadOnlyCollection<int> balLocIds,
        DateTime documentDate,
        int? excludeBatchNo,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Latest remaining history TrxDtTime for a BalLoc excluding a batch (rollback TransDate repair).
    /// </summary>
    Task<DateTime?> GetLatestRemainingMovementAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        int balLocId,
        int excludeBatchNo,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Tracking / RowVersion-safe TransDate repair. When the BalLoc is already tracked, mutates the
    /// tracked entity and defers persistence to the caller's SaveChanges; otherwise direct UPDATE.
    /// </summary>
    Task<int> SetBalLocTransDateAsync(
        AppDbContext db,
        int balLocId,
        string companyCode,
        string branchCode,
        DateTime? transDate,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// ROLLBACK (INV-05): remaining history later than (targetDate, targetMaxHistoryId) per BalLoc.
    /// </summary>
    Task<IReadOnlyList<IvLaterMovementHit>> FindLaterRollbackMovementsAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        IReadOnlyCollection<(int BalLocId, DateTime TargetDate, int TargetMaxHistoryId)> targets,
        int excludeBatchNo,
        CancellationToken cancellationToken = default);

    Task<IvLot?> TryLockLotAsync(
        AppDbContext db,
        string companyCode,
        string iCode,
        string lotNo,
        CancellationToken cancellationToken = default);

    IvLot StageNewTransferLot(
        AppDbContext db,
        string companyCode,
        string iCode,
        string lotNo,
        string? sourceType,
        string? sourceDocNo,
        DateTime? receiptDate,
        string? userId);
}

/// <summary>
/// Sole production writer of <see cref="IvBalLoc.StdQty"/>.
/// SQL Server uses UPDLOCK/HOLDLOCK; SQLite uses tracked loads for business-logic tests only.
/// </summary>
public sealed class IvStockPostingRepository : IIvStockPostingRepository
{
    public async Task<IvTrxBatch?> LockBatchForUpdateAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        int batchNo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        var company = (companyCode ?? string.Empty).Trim();
        var branch = (branchCode ?? string.Empty).Trim();

        if (db.Database.IsSqlServer())
        {
            return await db.IvTrxBatches
                .FromSqlInterpolated($@"
SELECT *
FROM dbo.IvTrxBatch WITH (UPDLOCK, HOLDLOCK)
WHERE CompanyCode = {company}
  AND BranchCode = {branch}
  AND BatchNo = {batchNo}")
                .AsTracking()
                .FirstOrDefaultAsync(cancellationToken);
        }

        return await db.IvTrxBatches
            .FirstOrDefaultAsync(
                x => x.CompanyCode == company && x.BranchCode == branch && x.BatchNo == batchNo,
                cancellationToken);
    }

    public Task<IvTrxBatch?> LockSpBatchByInvoiceRefAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        string invNo,
        CancellationToken cancellationToken = default) =>
        LockSpBatchByRefAsync(db, companyCode, branchCode, invNo, cancellationToken);

    public async Task<IvTrxBatch?> LockSpBatchByRefAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        string documentNo,
        CancellationToken cancellationToken = default) =>
        await LockBatchByTrxTypeAndRefAsync(
            db, companyCode, branchCode, "SP", documentNo, cancellationToken);

    public async Task<IvTrxBatch?> LockBatchByTrxTypeAndRefAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        string trxType,
        string refNo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        var company = (companyCode ?? string.Empty).Trim();
        var branch = (branchCode ?? string.Empty).Trim();
        var type = (trxType ?? string.Empty).Trim();
        var no = (refNo ?? string.Empty).Trim();

        List<IvTrxBatch> rows;
        if (db.Database.IsSqlServer())
        {
            rows = await db.IvTrxBatches
                .FromSqlInterpolated($@"
SELECT *
FROM dbo.IvTrxBatch WITH (UPDLOCK, HOLDLOCK)
WHERE CompanyCode = {company}
  AND BranchCode = {branch}
  AND TrxType = {type}
  AND RefNo = {no}")
                .AsTracking()
                .ToListAsync(cancellationToken);
        }
        else
        {
            rows = await db.IvTrxBatches
                .Where(x =>
                    x.CompanyCode == company
                    && x.BranchCode == branch
                    && x.TrxType == type
                    && x.RefNo == no)
                .ToListAsync(cancellationToken);
        }

        if (rows.Count > 1)
        {
            throw new InvalidOperationException($"Multiple {type} batches exist for RefNo {no}.");
        }

        return rows.SingleOrDefault();
    }

    public async Task<IReadOnlyList<IvTrxBatchDetail>> LoadDetailsForBatchAsync(
        AppDbContext db,
        int batchId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        return await db.IvTrxBatchDetails
            .Where(x => x.BatchId == batchId
                && x.DocumentRevision == db.IvTrxBatchDetails
                    .Where(d => d.BatchId == batchId)
                    .Select(d => (int?)d.DocumentRevision).Max())
            .OrderBy(x => x.TrxLineNo)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyDictionary<string, IvStockMaster>> LockStockMastersAsync(
        AppDbContext db,
        string companyCode,
        IEnumerable<string> iCodes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        var company = (companyCode ?? string.Empty).Trim();
        var codes = iCodes
            .Select(x => (x ?? string.Empty).Trim())
            .Where(x => x.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (codes.Count == 0)
        {
            return new Dictionary<string, IvStockMaster>(StringComparer.OrdinalIgnoreCase);
        }

        var result = new Dictionary<string, IvStockMaster>(StringComparer.OrdinalIgnoreCase);

        if (db.Database.IsSqlServer())
        {
            foreach (var code in codes)
            {
                var row = await db.IvStockMasters
                    .FromSqlInterpolated($@"
SELECT *
FROM dbo.IvStockMaster WITH (UPDLOCK, HOLDLOCK)
WHERE CompanyCode = {company}
  AND ICode = {code}")
                    .AsTracking()
                    .FirstOrDefaultAsync(cancellationToken);
                if (row is not null)
                {
                    result[row.ICode] = row;
                }
            }

            return result;
        }

        var rows = await db.IvStockMasters
            .Where(x => x.CompanyCode == company && codes.Contains(x.ICode))
            .ToListAsync(cancellationToken);
        foreach (var row in rows)
        {
            result[row.ICode] = row;
        }

        return result;
    }

    public IReadOnlyList<IvStockSliceKey> GetOrderedStockSlices(IEnumerable<IvStockSliceKey> slices) =>
        slices
            .Distinct()
            .OrderBy(x => x)
            .ToList();

    public async Task<IReadOnlyDictionary<IvStockSliceKey, IvBalLoc>> LockBalanceSlicesAsync(
        AppDbContext db,
        IReadOnlyList<IvStockSliceKey> orderedSlices,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(orderedSlices);

        var map = new Dictionary<IvStockSliceKey, IvBalLoc>();
        foreach (var slice in orderedSlices)
        {
            var row = await LockBalLocExactAsync(db, slice, forUpdate: true, cancellationToken);
            if (row is not null)
            {
                map[slice] = row;
            }
        }

        return map;
    }

    public async Task<IvLot> FindOrCreateLotAsync(
        AppDbContext db,
        string companyCode,
        string iCode,
        string lotNo,
        string? sourceType,
        string? sourceDocNo,
        DateTime? receiptDate,
        DateTime? expiryDate,
        string? userId,
        string? supplierCode = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        var company = (companyCode ?? string.Empty).Trim();
        var code = (iCode ?? string.Empty).Trim();
        var lot = (lotNo ?? string.Empty).Trim();
        if (lot.Length == 0)
        {
            throw new InvalidOperationException("Lot number is required for lot find/create.");
        }

        var supplier = string.IsNullOrWhiteSpace(supplierCode) ? null : supplierCode.Trim();
        if (supplier is { Length: > 60 })
        {
            throw new InvalidOperationException("Supplier code must be at most 60 characters.");
        }

        var existing = await LockLotExactAsync(db, company, code, lot, forUpdate: true, cancellationToken);
        if (existing is not null)
        {
            if (sourceType != "FG" && await db.ProductionFinishedGoodLotOriginRows.AnyAsync(x => x.LotId == existing.Id, cancellationToken))
                throw new InvalidOperationException("This lot is owned by finished production. Use an FG receipt with matching origin for a top-up.");
            return existing;
        }

        var now = DateTime.UtcNow;
        var entity = new IvLot
        {
            CompanyCode = company,
            ICode = code,
            LotNo = lot,
            SourceType = sourceType,
            SourceDocNo = sourceDocNo,
            SupplierCode = supplier,
            ReceiptDate = receiptDate,
            ExpiryDate = expiryDate,
            IsActive = true,
            CreatedDate = now,
            CreatedBy = Truncate(userId, 10)
        };

        db.IvLots.Add(entity);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return entity;
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            db.Entry(entity).State = EntityState.Detached;
            var raced = await LockLotExactAsync(db, company, code, lot, forUpdate: true, cancellationToken);
            if (raced is null)
            {
                throw;
            }

            return raced;
        }
    }

    public async Task<IvBalLoc> FindOrCreateBalLocAsync(
        AppDbContext db,
        IvStockSliceKey slice,
        int? lotId,
        string? stdUom,
        string? userId,
        DateTime? transDate,
        string? locationCode,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);

        var existing = await LockBalLocExactAsync(db, slice, forUpdate: true, cancellationToken);
        if (existing is not null)
        {
            StampLocationIfMissing(existing, locationCode);
            return existing;
        }

        var now = DateTime.UtcNow;
        var entity = new IvBalLoc
        {
            CompanyCode = slice.CompanyCode,
            BranchCode = slice.BranchCode,
            ICode = slice.ICode,
            WhCode = slice.WhCode,
            LocCode = slice.LocCode,
            LotNo = slice.LotNo,
            IStatus = slice.IStatus,
            LotId = lotId,
            StdQty = 0m,
            StdUom = Truncate(stdUom, 10),
            TransDate = transDate,
            LocationCode = Truncate(locationCode, 10),
            CreatedDate = now,
            CreatedBy = Truncate(userId, 10)
        };

        db.IvBalLocs.Add(entity);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return entity;
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            db.Entry(entity).State = EntityState.Detached;
            var raced = await LockBalLocExactAsync(db, slice, forUpdate: true, cancellationToken);
            if (raced is null)
            {
                throw;
            }

            StampLocationIfMissing(raced, locationCode);
            return raced;
        }
    }

    public async Task<IReadOnlyList<IvTrxHistory>> LoadHistoryForBatchAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        int batchNo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        var company = (companyCode ?? string.Empty).Trim();
        var branch = (branchCode ?? string.Empty).Trim();
        var all = await db.IvTrxHistories
            .Where(x => x.CompanyCode == company && x.BranchCode == branch && x.BatchNo == batchNo)
            .OrderBy(x => x.PostingLineNo ?? x.TrxLineNo)
            .ThenBy(x => x.TrxLineNo)
            .ToListAsync(cancellationToken);
        return CurrentGeneration(all);
    }

    public async Task<IReadOnlyList<IvTrxHistory>> LoadHistoryGenerationAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        int batchNo,
        int documentRevision,
        long? stockPostingId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        var company = (companyCode ?? string.Empty).Trim();
        var branch = (branchCode ?? string.Empty).Trim();
        return await db.IvTrxHistories
            .Where(x => x.CompanyCode == company
                && x.BranchCode == branch
                && x.BatchNo == batchNo
                && (x.LedgerVersion == null
                    ? documentRevision == 0 && stockPostingId == null
                    : x.DocumentRevision == documentRevision && x.StockPostingId == stockPostingId))
            .OrderBy(x => x.PostingLineNo ?? x.TrxLineNo)
            .ToListAsync(cancellationToken);
    }

    public async Task<bool> HistoryExistsForBatchAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        int batchNo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        var company = (companyCode ?? string.Empty).Trim();
        var branch = (branchCode ?? string.Empty).Trim();
        var rows = await db.IvTrxHistories
            .Where(x => x.CompanyCode == company && x.BranchCode == branch && x.BatchNo == batchNo)
            .ToListAsync(cancellationToken);
        return CurrentGeneration(rows).Count > 0;
    }

    private static IReadOnlyList<IvTrxHistory> CurrentGeneration(IReadOnlyList<IvTrxHistory> rows)
    {
        var reversed = rows
            .Where(x => x.ReversesHistoryId.HasValue)
            .Select(x => x.ReversesHistoryId!.Value)
            .ToHashSet();
        return rows
            .Where(x => (x.EntryRole is null or "ORIGINAL") && !reversed.Contains(x.Id))
            .ToList();
    }

    public void AddHistory(AppDbContext db, IvTrxHistory history)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(history);
        db.IvTrxHistories.Add(history);
    }

    public void RemoveHistory(AppDbContext db, IEnumerable<IvTrxHistory> rows)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(rows);
        var materialized = rows.ToArray();
        if (materialized.Any(x => x.LedgerVersion == 2 || x.StockPostingId.HasValue))
            throw new InvalidOperationException("V2 inventory history is append-only; append a reversal generation.");
        db.IvTrxHistories.RemoveRange(materialized);
    }

    public async Task<IvBalLocLockResult?> LockBalLocByIdForTenantAsync(
        AppDbContext db,
        int id,
        string companyCode,
        string branchCode,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        var company = (companyCode ?? string.Empty).Trim();
        var branch = (branchCode ?? string.Empty).Trim();
        if (id <= 0)
        {
            return null;
        }

        IvBalLoc? row;
        if (db.Database.IsSqlServer())
        {
            row = await db.IvBalLocs
                .FromSqlInterpolated($@"
SELECT *
FROM dbo.IvBalLoc WITH (UPDLOCK, HOLDLOCK)
WHERE ID = {id}
  AND CompanyCode = {company}
  AND BranchCode = {branch}")
                .AsNoTracking()
                .FirstOrDefaultAsync(cancellationToken);
        }
        else
        {
            row = await db.IvBalLocs
                .AsNoTracking()
                .FirstOrDefaultAsync(
                    x => x.Id == id && x.CompanyCode == company && x.BranchCode == branch,
                    cancellationToken);
        }

        return row is null
            ? null
            : new IvBalLocLockResult
            {
                Id = row.Id,
                CompanyCode = row.CompanyCode,
                BranchCode = row.BranchCode,
                ICode = row.ICode,
                WhCode = row.WhCode,
                LocCode = row.LocCode,
                LotNo = row.LotNo,
                IStatus = row.IStatus,
                LocationCode = row.LocationCode,
                TransDate = row.TransDate,
                StdQty = row.StdQty,
                StdUom = row.StdUom,
                LotId = row.LotId,
                PriceEvidence = row.PriceEvidence,
                UnitPrice = row.UnitPrice
            };
    }

    public async Task<int> DecreaseBalLocQtyAsync(
        AppDbContext db,
        int id,
        string companyCode,
        string branchCode,
        decimal qty,
        DateTime? transDate,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        var company = (companyCode ?? string.Empty).Trim();
        var branch = (branchCode ?? string.Empty).Trim();
        var now = DateTime.UtcNow;
        if (db.Database.IsSqlServer())
        {
            // Match IvBalLoc.StdQty (decimal(18,4)); untyped raw SQL decimals default to scale 2.
            var quantity = new SqlParameter("@quantity", System.Data.SqlDbType.Decimal)
            {
                Precision = 18, Scale = 4, Value = qty
            };
            return await db.Database.ExecuteSqlInterpolatedAsync($@"
UPDATE dbo.IvBalLoc
SET StdQty = StdQty - {quantity},
    TransDate = {transDate},
    Updated = {now}
WHERE ID = {id}
  AND CompanyCode = {company}
  AND BranchCode = {branch}
  AND StdQty >= @quantity", cancellationToken);
        }

        // SQLite / tests: mutate then detach so SaveChanges cannot overwrite StdQty later.
        var row = await db.IvBalLocs
            .FirstOrDefaultAsync(
                x => x.Id == id
                     && x.CompanyCode == company
                     && x.BranchCode == branch
                     && x.StdQty >= qty,
                cancellationToken);
        if (row is null)
        {
            return 0;
        }

        row.StdQty -= qty;
        row.TransDate = transDate;
        row.ModifiedDate = now;
        await db.SaveChangesAsync(cancellationToken);
        db.Entry(row).State = EntityState.Detached;
        return 1;
    }

    public async Task<int> IncreaseBalLocQtyAsync(
        AppDbContext db,
        int id,
        string companyCode,
        string branchCode,
        decimal qty,
        DateTime? transDate,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        var company = (companyCode ?? string.Empty).Trim();
        var branch = (branchCode ?? string.Empty).Trim();
        var now = DateTime.UtcNow;
        if (db.Database.IsSqlServer())
        {
            // Match IvBalLoc.StdQty (decimal(18,4)); untyped raw SQL decimals default to scale 2.
            var quantity = new SqlParameter("@quantity", System.Data.SqlDbType.Decimal)
            {
                Precision = 18, Scale = 4, Value = qty
            };
            return await db.Database.ExecuteSqlInterpolatedAsync($@"
UPDATE dbo.IvBalLoc
SET StdQty = StdQty + {quantity},
    TransDate = {transDate},
    Updated = {now}
WHERE ID = {id}
  AND CompanyCode = {company}
  AND BranchCode = {branch}", cancellationToken);
        }

        var row = await db.IvBalLocs
            .FirstOrDefaultAsync(
                x => x.Id == id && x.CompanyCode == company && x.BranchCode == branch,
                cancellationToken);
        if (row is null)
        {
            return 0;
        }

        row.StdQty += qty;
        row.TransDate = transDate;
        row.ModifiedDate = now;
        await db.SaveChangesAsync(cancellationToken);
        db.Entry(row).State = EntityState.Detached;
        return 1;
    }

    public async Task<IReadOnlyList<IvLaterMovementHit>> FindLaterDayMovementsAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        IReadOnlyCollection<int> balLocIds,
        DateTime documentDate,
        int? excludeBatchNo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (balLocIds.Count == 0)
            return Array.Empty<IvLaterMovementHit>();

        var company = (companyCode ?? string.Empty).Trim();
        var branch = (branchCode ?? string.Empty).Trim();
        var ids = balLocIds.Distinct().ToArray();
        var dayEnd = documentDate.Date.AddDays(1);

        var query = db.IvTrxHistories.AsNoTracking()
            .Where(x => x.CompanyCode == company
                        && x.BranchCode == branch
                        && x.TrxDtTime >= dayEnd
                        && ((x.FromBalLocId.HasValue && ids.Contains(x.FromBalLocId.Value))
                            || (x.ToBalLocId.HasValue && ids.Contains(x.ToBalLocId.Value))));

        if (excludeBatchNo is int exclude)
            query = query.Where(x => x.BatchNo != exclude);

        var rows = await query
            .OrderBy(x => x.TrxDtTime)
            .ThenBy(x => x.Id)
            .Select(x => new
            {
                x.Id,
                x.BatchNo,
                x.TrxDtTime,
                x.ICode,
                x.FrWarehouse,
                x.ToWarehouse,
                x.FrLotNo,
                x.ToLotNo,
                x.FromBalLocId,
                x.ToBalLocId
            })
            .ToListAsync(cancellationToken);

        var hits = new List<IvLaterMovementHit>();
        foreach (var row in rows)
        {
            if (row.FromBalLocId is int fromId && ids.Contains(fromId))
            {
                hits.Add(new IvLaterMovementHit(
                    fromId, row.Id, row.BatchNo, row.TrxDtTime, row.ICode,
                    row.FrWarehouse, row.FrLotNo));
            }

            if (row.ToBalLocId is int toId && ids.Contains(toId) && toId != row.FromBalLocId)
            {
                hits.Add(new IvLaterMovementHit(
                    toId, row.Id, row.BatchNo, row.TrxDtTime, row.ICode,
                    row.ToWarehouse, row.ToLotNo));
            }
        }

        return hits;
    }

    public async Task<DateTime?> GetLatestRemainingMovementAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        int balLocId,
        int excludeBatchNo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        var company = (companyCode ?? string.Empty).Trim();
        var branch = (branchCode ?? string.Empty).Trim();

        return await db.IvTrxHistories.AsNoTracking()
            .Where(x => x.CompanyCode == company
                        && x.BranchCode == branch
                        && x.BatchNo != excludeBatchNo
                        && ((x.FromBalLocId == balLocId) || (x.ToBalLocId == balLocId)))
            .OrderByDescending(x => x.TrxDtTime)
            .ThenByDescending(x => x.Id)
            .Select(x => (DateTime?)x.TrxDtTime)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<int> SetBalLocTransDateAsync(
        AppDbContext db,
        int balLocId,
        string companyCode,
        string branchCode,
        DateTime? transDate,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        var company = (companyCode ?? string.Empty).Trim();
        var branch = (branchCode ?? string.Empty).Trim();
        var now = DateTime.UtcNow;

        var tracked = db.IvBalLocs.Local
            .FirstOrDefault(x => x.Id == balLocId
                                 && string.Equals(x.CompanyCode, company, StringComparison.OrdinalIgnoreCase)
                                 && string.Equals(x.BranchCode, branch, StringComparison.OrdinalIgnoreCase));
        if (tracked is not null)
        {
            tracked.TransDate = transDate;
            tracked.ModifiedDate = now;
            return 1;
        }

        if (db.Database.IsSqlServer())
        {
            return await db.Database.ExecuteSqlInterpolatedAsync($@"
UPDATE dbo.IvBalLoc
SET TransDate = {transDate},
    Updated = {now}
WHERE ID = {balLocId}
  AND CompanyCode = {company}
  AND BranchCode = {branch}", cancellationToken);
        }

        var row = await db.IvBalLocs
            .FirstOrDefaultAsync(
                x => x.Id == balLocId && x.CompanyCode == company && x.BranchCode == branch,
                cancellationToken);
        if (row is null)
            return 0;

        row.TransDate = transDate;
        row.ModifiedDate = now;
        await db.SaveChangesAsync(cancellationToken);
        db.Entry(row).State = EntityState.Detached;
        return 1;
    }

    public async Task<IReadOnlyList<IvLaterMovementHit>> FindLaterRollbackMovementsAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        IReadOnlyCollection<(int BalLocId, DateTime TargetDate, int TargetMaxHistoryId)> targets,
        int excludeBatchNo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (targets.Count == 0)
            return Array.Empty<IvLaterMovementHit>();

        var company = (companyCode ?? string.Empty).Trim();
        var branch = (branchCode ?? string.Empty).Trim();
        var ids = targets.Select(x => x.BalLocId).Distinct().ToArray();
        var byId = targets.ToDictionary(x => x.BalLocId, x => x);

        var candidates = await db.IvTrxHistories.AsNoTracking()
            .Where(x => x.CompanyCode == company
                        && x.BranchCode == branch
                        && x.BatchNo != excludeBatchNo
                        && ((x.FromBalLocId.HasValue && ids.Contains(x.FromBalLocId.Value))
                            || (x.ToBalLocId.HasValue && ids.Contains(x.ToBalLocId.Value))))
            .Select(x => new
            {
                x.Id,
                x.BatchNo,
                x.TrxDtTime,
                x.ICode,
                x.FrWarehouse,
                x.ToWarehouse,
                x.FrLotNo,
                x.ToLotNo,
                x.FromBalLocId,
                x.ToBalLocId
            })
            .ToListAsync(cancellationToken);

        var hits = new List<IvLaterMovementHit>();
        foreach (var row in candidates)
        {
            void Consider(int balLocId, string? wh, string? lot)
            {
                if (!byId.TryGetValue(balLocId, out var target))
                    return;

                var laterDate = row.TrxDtTime.Date > target.TargetDate.Date;
                var laterSameDay = row.TrxDtTime.Date == target.TargetDate.Date
                                   && row.Id > target.TargetMaxHistoryId;
                if (!laterDate && !laterSameDay)
                    return;

                hits.Add(new IvLaterMovementHit(
                    balLocId, row.Id, row.BatchNo, row.TrxDtTime, row.ICode, wh, lot));
            }

            if (row.FromBalLocId is int fromId)
                Consider(fromId, row.FrWarehouse, row.FrLotNo);
            if (row.ToBalLocId is int toId && toId != row.FromBalLocId)
                Consider(toId, row.ToWarehouse, row.ToLotNo);
        }

        return hits;
    }

    private static async Task<IvBalLoc?> LockBalLocExactAsync(
        AppDbContext db,
        IvStockSliceKey slice,
        bool forUpdate,
        CancellationToken cancellationToken)
    {
        if (db.Database.IsSqlServer())
        {
            // Exact unique-key lookup + HOLDLOCK enables key-range protection when the row is missing.
            // Hint is a fixed allow-list string (not user input).
            if (forUpdate)
            {
                return await db.IvBalLocs
                    .FromSqlInterpolated($@"
SELECT *
FROM dbo.IvBalLoc WITH (UPDLOCK, HOLDLOCK)
WHERE CompanyCode = {slice.CompanyCode}
  AND BranchCode = {slice.BranchCode}
  AND ICode = {slice.ICode}
  AND WHCode = {slice.WhCode}
  AND LocCode = {slice.LocCode}
  AND LotNo = {slice.LotNo}
  AND IStatus = {slice.IStatus}")
                    .AsTracking()
                    .FirstOrDefaultAsync(cancellationToken);
            }

            return await db.IvBalLocs
                .FromSqlInterpolated($@"
SELECT *
FROM dbo.IvBalLoc WITH (HOLDLOCK)
WHERE CompanyCode = {slice.CompanyCode}
  AND BranchCode = {slice.BranchCode}
  AND ICode = {slice.ICode}
  AND WHCode = {slice.WhCode}
  AND LocCode = {slice.LocCode}
  AND LotNo = {slice.LotNo}
  AND IStatus = {slice.IStatus}")
                .AsTracking()
                .FirstOrDefaultAsync(cancellationToken);
        }

        return await db.IvBalLocs
            .FirstOrDefaultAsync(
                x => x.CompanyCode == slice.CompanyCode
                     && x.BranchCode == slice.BranchCode
                     && x.ICode == slice.ICode
                     && x.WhCode == slice.WhCode
                     && x.LocCode == slice.LocCode
                     && x.LotNo == slice.LotNo
                     && x.IStatus == slice.IStatus,
                cancellationToken);
    }

    private static async Task<IvLot?> LockLotExactAsync(
        AppDbContext db,
        string companyCode,
        string iCode,
        string lotNo,
        bool forUpdate,
        CancellationToken cancellationToken)
    {
        if (db.Database.IsSqlServer())
        {
            if (forUpdate)
            {
                return await db.IvLots
                    .FromSqlInterpolated($@"
SELECT *
FROM dbo.IvLot WITH (UPDLOCK, HOLDLOCK)
WHERE CompanyCode = {companyCode}
  AND ICode = {iCode}
  AND LotNo = {lotNo}")
                    .AsTracking()
                    .FirstOrDefaultAsync(cancellationToken);
            }

            return await db.IvLots
                .FromSqlInterpolated($@"
SELECT *
FROM dbo.IvLot WITH (HOLDLOCK)
WHERE CompanyCode = {companyCode}
  AND ICode = {iCode}
  AND LotNo = {lotNo}")
                .AsTracking()
                .FirstOrDefaultAsync(cancellationToken);
        }

        return await db.IvLots
            .FirstOrDefaultAsync(
                x => x.CompanyCode == companyCode && x.ICode == iCode && x.LotNo == lotNo,
                cancellationToken);
    }

    public Task<IvLot?> TryLockLotAsync(
        AppDbContext db,
        string companyCode,
        string iCode,
        string lotNo,
        CancellationToken cancellationToken = default) =>
        LockLotExactAsync(db, companyCode, iCode, lotNo, forUpdate: true, cancellationToken);

    public IvLot StageNewTransferLot(
        AppDbContext db,
        string companyCode,
        string iCode,
        string lotNo,
        string? sourceType,
        string? sourceDocNo,
        DateTime? receiptDate,
        string? userId)
    {
        ArgumentNullException.ThrowIfNull(db);
        var company = (companyCode ?? string.Empty).Trim();
        var code = (iCode ?? string.Empty).Trim();
        var lot = (lotNo ?? string.Empty).Trim();
        if (lot.Length == 0)
        {
            throw new InvalidOperationException("Lot number is required for transfer destination lot.");
        }

        var now = DateTime.UtcNow;
        var entity = new IvLot
        {
            CompanyCode = company,
            ICode = code,
            LotNo = lot,
            SourceType = sourceType,
            SourceDocNo = sourceDocNo,
            ReceiptDate = receiptDate,
            ExpiryDate = null,
            IsActive = true,
            CreatedDate = now,
            CreatedBy = Truncate(userId, 10)
        };

        db.IvLots.Add(entity);
        return entity;
    }

    private static bool IsUniqueViolation(DbUpdateException ex)
    {
        if (ex.InnerException is SqlException sql)
        {
            return sql.Number is 2601 or 2627;
        }

        var message = ex.InnerException?.Message ?? ex.Message;
        return message.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase)
               || message.Contains("unique", StringComparison.OrdinalIgnoreCase)
               || message.Contains("2627", StringComparison.Ordinal)
               || message.Contains("2601", StringComparison.Ordinal);
    }

    private static void StampLocationIfMissing(IvBalLoc row, string? locationCode)
    {
        if (!string.IsNullOrWhiteSpace(row.LocationCode))
        {
            return;
        }

        var stamped = Truncate(locationCode, 10);
        if (stamped is null)
        {
            return;
        }

        row.LocationCode = stamped;
    }

    private static string? Truncate(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max];
    }
}
