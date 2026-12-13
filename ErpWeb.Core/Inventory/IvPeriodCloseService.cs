using ErpWeb.Core.Menus;
using ErpWeb.Core.Production;
using ErpWeb.Core.Services;
using ErpWeb.Core.StockLedger;
using ErpWeb.Core.StockLedger.Costing;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Production;
using ErpWeb.Model.Entities.StockLedger;
using ErpWeb.Model.Repositories.Inventory;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ErpWeb.Core.Inventory;

/// <inheritdoc cref="IIvPeriodCloseService"/>
public sealed partial class IvPeriodCloseService : IIvPeriodCloseService
{
    private const string ConcurrencyMessage = "The period was changed by another user. Reload and try again.";

    /// <summary>Menus this service serves: the action screen and the read-only inquiry screen.</summary>
    private static readonly HashSet<string> KnownMenus = new(StringComparer.OrdinalIgnoreCase)
    {
        MenuCodes.InventoryPeriodClose,
        MenuCodes.InventoryPeriodCloseInq
    };

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IInventoryTenantContext _tenant;
    private readonly IAccessRightService _accessRights;
    private readonly ICurrentDateService _currentDate;
    private readonly IIvInventoryReconciliationService _reconciliation;
    private readonly ILogger<IvPeriodCloseService> _logger;

    public IvPeriodCloseService(
        IDbContextFactory<AppDbContext> dbFactory,
        IInventoryTenantContext tenant,
        IAccessRightService accessRights,
        ICurrentDateService currentDate,
        IIvInventoryReconciliationService reconciliation,
        ILogger<IvPeriodCloseService> logger)
    {
        _dbFactory = dbFactory;
        _tenant = tenant;
        _accessRights = accessRights;
        _currentDate = currentDate;
        _reconciliation = reconciliation;
        _logger = logger;
    }

    // ── Read ─────────────────────────────────────────────────────────────────────────────────────

    public async Task<IvPeriodCloseResult> ListAsync(CancellationToken cancellationToken = default)
    {
        var context = await ResolveAsync(MenuCodes.InventoryPeriodClose, cancellationToken);
        if (!context.Succeeded)
        {
            return IvPeriodCloseResult.Fail(context.Error!);
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var headers = await db.IvPeriodCloseHdrs.AsNoTracking()
            .Where(x => x.CompanyCode == context.CompanyCode && x.BranchCode == context.BranchCode)
            .OrderByDescending(x => x.PeriodFrom)
            .ToListAsync(cancellationToken);
        var canViewPrice = await _accessRights.CanAsync(context.MenuCode!, PermissionCodes.ViewPrice, cancellationToken);
        var (mappedHeaders, _) = await MapHeadersForUserAsync(db, headers, canViewPrice, cancellationToken);

        return IvPeriodCloseResult.OkList(new IvPeriodCloseListPage
        {
            Headers = mappedHeaders,
            Next = ComputeNextPeriod(headers, _currentDate.Today)
        });
    }

    public async Task<IvPeriodCloseResult> GetAsync(int id, CancellationToken cancellationToken = default)
    {
        var context = await ResolveAsync(MenuCodes.InventoryPeriodClose, cancellationToken);
        if (!context.Succeeded)
        {
            return IvPeriodCloseResult.Fail(context.Error!);
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var header = await db.IvPeriodCloseHdrs.AsNoTracking()
            .FirstOrDefaultAsync(
                x => x.Id == id && x.CompanyCode == context.CompanyCode && x.BranchCode == context.BranchCode,
                cancellationToken);
        if (header is null)
        {
            return IvPeriodCloseResult.Fail("Closed period was not found.");
        }

        var canViewPrice = await _accessRights.CanAsync(context.MenuCode!, PermissionCodes.ViewPrice, cancellationToken);
        return IvPeriodCloseResult.OkDocument(await BuildDocumentAsync(db, header, canViewPrice, cancellationToken));
    }

    // ── Close / reopen ───────────────────────────────────────────────────────────────────────────

    public async Task<IvPeriodCloseResult> CloseAsync(
        IvPeriodCloseRequest? request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            return IvPeriodCloseResult.Fail("Save request is required.");
        }

        var context = await ResolveAsync(MenuCodes.InventoryPeriodClose, cancellationToken);
        if (!context.Succeeded)
        {
            return IvPeriodCloseResult.Fail(context.Error!);
        }

        if (!await _accessRights.CanAsync(context.MenuCode!, PermissionCodes.Close, cancellationToken))
        {
            return IvPeriodCloseResult.Fail("Not authorized.");
        }

        var periodFrom = request.PeriodFrom.Date;
        var periodTo = request.PeriodTo.Date;
        if (periodFrom > periodTo)
        {
            return IvPeriodCloseResult.Fail("Period start date must be on or before the period end date.");
        }

        if (periodTo > _currentDate.Today)
        {
            return IvPeriodCloseResult.Fail(
                "Period end date cannot be in the future — a partial month cannot be closed.");
        }

        var company = context.CompanyCode!;
        var branch = context.BranchCode!;

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        await new ErpWeb.Core.StockLedger.BranchStockTransactionLock()
            .AcquireAsync(db, company, branch, cancellationToken);

        var existing = await db.IvPeriodCloseHdrs
            .FirstOrDefaultAsync(
                x => x.CompanyCode == company && x.BranchCode == branch && x.PeriodFrom == periodFrom,
                cancellationToken);
        if (existing is not null && string.Equals(existing.Status, IvPeriodCloseStatuses.Closed, StringComparison.OrdinalIgnoreCase))
        {
            return IvPeriodCloseResult.Fail(
                $"Period {periodFrom:yyyy-MM} for {branch} has already been closed.");
        }
        if (existing is not null && existing.PeriodTo.Date != periodTo)
        {
            return IvPeriodCloseResult.Fail("A reopened period must be reclosed with its original end date.");
        }
        // New periods represent one month and must reach its last day. Keep the
        // original dates when reclosing a legacy partial period; its historical
        // snapshot remains subject to the existing full-month evidence checks.
        if (existing is null && periodTo != EndOfMonth(periodFrom))
        {
            return IvPeriodCloseResult.Fail(
                $"A new period must end on the last day of its starting month ({EndOfMonth(periodFrom):yyyy-MM-dd}).");
        }

        var closedHeaders = await db.IvPeriodCloseHdrs.AsNoTracking()
            .Where(x => x.CompanyCode == company && x.BranchCode == branch
                        && x.Status == IvPeriodCloseStatuses.Closed)
            .ToListAsync(cancellationToken);

        var priorClosed = closedHeaders
            .Where(x => x.PeriodTo < periodFrom)
            .OrderByDescending(x => x.PeriodTo)
            .ToList();
        var firstClose = priorClosed.Count == 0;

        // Reopening several periods makes the earlier ones open again. A re-close must
        // satisfy the same chronological rule as a first close; its old close does not
        // prove that the preceding period is still closed.
        var earlierReopened = await db.IvPeriodCloseHdrs.AsNoTracking()
            .Where(x => x.CompanyCode == company && x.BranchCode == branch
                        && x.Status == IvPeriodCloseStatuses.Reopened && x.PeriodFrom < periodFrom)
            .OrderBy(x => x.PeriodFrom)
            .Select(x => new { x.PeriodFrom, x.PeriodTo })
            .FirstOrDefaultAsync(cancellationToken);
        if (earlierReopened is not null)
        {
            return IvPeriodCloseResult.Fail(
                $"Cannot close: the earlier reopened period {earlierReopened.PeriodFrom:yyyy-MM-dd} "
                + $"to {earlierReopened.PeriodTo:yyyy-MM-dd} must be closed first.");
        }

        // Refuse old or damaged states in which a later/overlapping period is still closed.
        // Reopening it first preserves the order of the existing snapshots.
        if (closedHeaders.Any(x => x.PeriodTo >= periodFrom))
            return IvPeriodCloseResult.Fail("Cannot close: a later or overlapping period is still closed. Reopen it first.");

        // D6: every subsequent close, including a re-close, is contiguous.
        if (closedHeaders.Count > 0)
        {
            var maxClosedTo = closedHeaders.Max(x => x.PeriodTo);
            if (periodFrom != maxClosedTo.AddDays(1))
            {
                return IvPeriodCloseResult.Fail(
                    $"Periods must be contiguous. The next period must start on {maxClosedTo.AddDays(1):yyyy-MM-dd}.");
            }
        }

        // D4: a NEW batch dated inside the period blocks the close.
        var blockingBatchNos = await db.IvTrxBatches.AsNoTracking()
            .Where(x => x.CompanyCode == company && x.BranchCode == branch
                        && x.BatchStatus == IvBatchStatuses.New
                        && x.DeletedAtUtc == null
                        && x.TrxDtTime >= periodFrom && x.TrxDtTime < periodTo.AddDays(1))
            .Select(x => x.BatchNo)
            .OrderBy(x => x)
            .ToListAsync(cancellationToken);
        if (blockingBatchNos.Count > 0)
        {
            return IvPeriodCloseResult.Fail(
                $"Cannot close: {blockingBatchNos.Count} unposted batch(es) are dated inside the period "
                + $"({FormatBatchList(blockingBatchNos)}). Delete or post them first.");
        }

        // A first-close opening adjustment is permanent baseline evidence, not a new adjustment
        // in each subsequent period. D13 omits zero-closing rows, so refuse if that omission (or
        // missing snapshot rows) means the original per-slice baseline cannot be proven.
        var openingBaselineBySlice = new Dictionary<IvStockSliceKey, decimal>();
        if (!firstClose)
        {
            var firstHeader = priorClosed[^1];
            var firstRows = await db.IvPeriodCloseBals.AsNoTracking()
                .Where(x => x.PeriodCloseId == firstHeader.Id)
                .ToListAsync(cancellationToken);
            var baselineRows = firstRows.Where(x => IvQty.Round(x.OpeningAdjustQty) != 0m).ToList();
            if (firstRows.Count != firstHeader.LineCount
                || baselineRows.Count != firstHeader.OpeningAdjustSlices)
            {
                return IvPeriodCloseResult.Fail(
                    "Cannot close: first-period opening balance evidence is incomplete. "
                    + "Reconcile the original close before continuing.");
            }

            foreach (var row in baselineRows)
            {
                var slice = IvStockSliceKey.Create(
                    row.CompanyCode, row.BranchCode, row.ICode, row.WhCode, row.LocCode, row.LotNo, row.IStatus);
                if (!openingBaselineBySlice.TryAdd(slice, IvQty.Round(row.OpeningAdjustQty)))
                    return IvPeriodCloseResult.Fail("Cannot close: first-period opening balance evidence has duplicate slices.");
            }
        }

        // D9: reconciliation precondition (blocking findings refuse; UNEXPECTED_BALANCE is advisory).
        var recon = await _reconciliation.ReconcileAsync(
            MenuCodes.InventoryPeriodClose, null, null, cancellationToken);
        if (!recon.Succeeded)
        {
            return IvPeriodCloseResult.Fail(recon.ErrorMessage ?? "Reconciliation failed.");
        }

        var blockingFindings = recon.Findings
            .Where(f => BlockingFindingCodes.Contains(f.Code))
            .ToList();

        // Insight 3: on the FIRST close a pile with no ledger is the opening baseline being
        // established (UNEXPECTED_BALANCE), and its MISMATCH is absorbed as OpeningAdjustQty —
        // it must not block. The reconciliation service reports BOTH for a no-ledger pile, so
        // the MISMATCH whose slice also carries an UNEXPECTED_BALANCE is excluded here.
        if (firstClose)
        {
            var baselineSlices = recon.Findings
                .Where(f => string.Equals(f.Code, "UNEXPECTED_BALANCE", StringComparison.OrdinalIgnoreCase)
                            && f.Slice is not null)
                .Select(f => f.Slice!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            blockingFindings = blockingFindings
                .Where(f => !string.Equals(f.Code, "MISMATCH", StringComparison.OrdinalIgnoreCase)
                            || f.Slice is null
                            || !baselineSlices.Contains(f.Slice))
                .ToList();
        }
        else if (openingBaselineBySlice.Count > 0)
        {
            // Match by the actual balance identity rather than a display-formatted slice string.
            // Only the exact, previously recorded baseline may explain a reconciliation difference.
            var mismatchIds = blockingFindings
                .Where(f => string.Equals(f.Code, "MISMATCH", StringComparison.OrdinalIgnoreCase)
                            && f.BalLocId.HasValue)
                .Select(f => f.BalLocId!.Value)
                .Distinct()
                .ToArray();
            var mismatchBalances = await db.IvBalLocs.AsNoTracking()
                .Where(x => x.CompanyCode == company && x.BranchCode == branch && mismatchIds.Contains(x.Id))
                .ToListAsync(cancellationToken);
            var baselineByBalanceId = mismatchBalances.ToDictionary(
                x => x.Id,
                x => openingBaselineBySlice.GetValueOrDefault(IvStockSliceKey.Create(
                    x.CompanyCode, x.BranchCode, x.ICode, x.WhCode, x.LocCode, x.LotNo, x.IStatus)));
            blockingFindings = blockingFindings.Where(f =>
                !string.Equals(f.Code, "MISMATCH", StringComparison.OrdinalIgnoreCase)
                || f.BalLocId is not int id
                || !baselineByBalanceId.TryGetValue(id, out var baseline)
                || baseline == 0m
                || f.BalLocQty is not decimal balance
                || f.HistoryNetQty is not decimal history
                || IvQty.Round(balance - history) != baseline).ToList();
        }

        if (blockingFindings.Count > 0)
        {
            return IvPeriodCloseResult.Fail(
                $"Cannot close: {blockingFindings.Count} blocking reconciliation finding(s) — "
                + string.Join("; ", blockingFindings.Take(5).Select(f => $"{f.Code} {f.Message}"))
                + (blockingFindings.Count > 5 ? $" (+{blockingFindings.Count - 5} more)" : string.Empty));
        }

        // Carry-forward source: the immediately preceding CLOSED period's stored closing quantities.
        var priorClosingBySlice = new Dictionary<IvStockSliceKey, decimal>();
        if (!firstClose)
        {
            var priorId = priorClosed[0].Id;
            var priorRows = await db.IvPeriodCloseBals.AsNoTracking()
                .Where(x => x.PeriodCloseId == priorId)
                .ToListAsync(cancellationToken);
            foreach (var row in priorRows)
            {
                priorClosingBySlice[IvStockSliceKey.Create(
                    row.CompanyCode, row.BranchCode, row.ICode, row.WhCode, row.LocCode, row.LotNo, row.IStatus)] = row.ClosingQty;
            }
        }

        var snapshot = await BuildSnapshotAsync(
            db, company, branch, periodFrom, periodTo, priorClosingBySlice, openingBaselineBySlice,
            firstClose, cancellationToken);

        if (snapshot.CarryForwardMismatchSlices > 0)
        {
            return IvPeriodCloseResult.Fail(
                $"Cannot close: {snapshot.CarryForwardMismatchSlices} slice(s) fail carry-forward against the prior "
                + "close — history inside a previously closed period was mutated after the close.");
        }

        if (snapshot.D11Mismatches.Count > 0)
        {
            return IvPeriodCloseResult.Fail(FormatD11Refusal(snapshot.D11Mismatches));
        }

        var now = _currentDate.Now;
        var uid = Truncate(CurrentUserId(), 10);

        IvPeriodCloseHdr header;
        if (existing is not null)
        {
            header = existing;
            header.Status = IvPeriodCloseStatuses.Closed;
            header.ClosedBy = uid;
            header.ClosedOn = now;
            header.Remark = TruncateOptional(request.Remark, 250);
            header.ModifiedDate = now;
            header.ModifiedBy = uid;
            var oldLines = await db.IvPeriodCloseBals
                .Where(x => x.PeriodCloseId == header.Id)
                .ToListAsync(cancellationToken);
            db.IvPeriodCloseBals.RemoveRange(oldLines);
        }
        else
        {
            header = new IvPeriodCloseHdr
            {
                CompanyCode = company,
                BranchCode = branch,
                PeriodFrom = periodFrom,
                PeriodTo = periodTo,
                Status = IvPeriodCloseStatuses.Closed,
                ClosedBy = uid,
                ClosedOn = now,
                Remark = TruncateOptional(request.Remark, 250),
                CreatedDate = now,
                CreatedBy = uid,
                ModifiedDate = now,
                ModifiedBy = uid
            };
            db.IvPeriodCloseHdrs.Add(header);
        }

        header.LineCount = snapshot.Lines.Count;
        header.SkippedZeroSlices = snapshot.SkippedZeroSlices;
        header.OpeningAdjustSlices = snapshot.OpeningAdjustSlices;
        header.CarryForwardMismatchSlices = snapshot.CarryForwardMismatchSlices;
        header.CurrentBalanceCheckApplies = snapshot.CurrentBalanceCheckApplies;
        header.CurrentBalanceMismatchSlices = snapshot.CurrentBalanceMismatchSlices;
        header.UnpostedBatchCount = 0;
        header.ReconcileFindingCount = recon.Findings.Count;

        decimal totalOpening = 0m, totalIn = 0m, totalOut = 0m, totalClosing = 0m;
        foreach (var line in snapshot.Lines)
        {
            totalOpening += IvQty.Round(line.OpeningQty * line.UnitPrice);
            totalIn += IvQty.Round(line.InQty * line.UnitPrice);
            totalOut += IvQty.Round(line.OutQty * line.UnitPrice);
            totalClosing += line.ClosingValue;

            header.Lines.Add(new IvPeriodCloseBal
            {
                CompanyCode = company,
                BranchCode = branch,
                ICode = line.Slice.ICode,
                WhCode = line.Slice.WhCode,
                LocCode = line.Slice.LocCode,
                LotNo = line.Slice.LotNo,
                IStatus = line.Slice.IStatus,
                OpeningQty = line.OpeningQty,
                OpeningAdjustQty = line.OpeningAdjustQty,
                InQty = line.InQty,
                OutQty = line.OutQty,
                AdjustNetQty = line.AdjustNetQty,
                ClosingQty = line.ClosingQty,
                StdUom = line.StdUom,
                UnitPrice = line.UnitPrice,
                ClosingValue = line.ClosingValue,
                LegCount = line.LegCount,
                CarryForwardOk = line.CarryForwardOk,
                CurrentBalanceDelta = line.CurrentBalanceDelta,
                CreatedDate = now,
                CreatedBy = uid
            });
        }

        header.TotalOpeningValue = totalOpening;
        header.TotalInValue = totalIn;
        header.TotalOutValue = totalOut;
        header.TotalClosingValue = totalClosing;

        var quantityCloseError = await AppendQuantityPeriodSnapshotAsync(
            db, company, branch, periodFrom, periodTo, snapshot, uid, cancellationToken);
        if (quantityCloseError is not null)
            return IvPeriodCloseResult.Fail(quantityCloseError);

        var valuationCloseError = await StockValuationSnapshotBuilder.AppendAsync(
            db, company, branch, periodFrom, periodTo, uid, cancellationToken);
        if (valuationCloseError is not null)
        {
            return IvPeriodCloseResult.Fail(valuationCloseError);
        }

        // The physical snapshot excludes zero-closing slices and its price is an allocation
        // estimate. Financial totals must come from the full sealed valuation generation.
        var valuationSnapshot = db.ChangeTracker.Entries<StockValuationPeriodSnapshotHdr>()
            .Where(x => x.State == EntityState.Added && x.Entity.CompanyCode == company
                        && x.Entity.BranchCode == branch && x.Entity.PeriodKey == periodFrom.ToString("yyyy-MM"))
            .Select(x => x.Entity).SingleOrDefault();
        if (valuationSnapshot is not null)
        {
            header.TotalOpeningValue = IvQty.Round(valuationSnapshot.Lines.Sum(x => x.OpeningValue));
            header.TotalInValue = IvQty.Round(valuationSnapshot.Lines.Sum(x => x.InValue));
            header.TotalOutValue = IvQty.Round(valuationSnapshot.Lines.Sum(x => x.OutValue));
            header.TotalClosingValue = IvQty.Round(valuationSnapshot.Lines.Sum(x => x.ClosingValue));
        }

        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        _logger.LogInformation(
            "Period close saved. Company={Company} Branch={Branch} Period={PeriodFrom:yyyy-MM}..{PeriodTo:yyyy-MM} Lines={Lines}",
            company, branch, periodFrom, periodTo, snapshot.Lines.Count);

        return IvPeriodCloseResult.OkClosed(header.Id);
    }

    public async Task<IvPeriodCloseResult> ReopenAsync(
        IvPeriodCloseRequest? request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            return IvPeriodCloseResult.Fail("Save request is required.");
        }

        var context = await ResolveAsync(MenuCodes.InventoryPeriodClose, cancellationToken);
        if (!context.Succeeded)
        {
            return IvPeriodCloseResult.Fail(context.Error!);
        }

        if (!await _accessRights.CanAsync(context.MenuCode!, PermissionCodes.Reopen, cancellationToken))
        {
            return IvPeriodCloseResult.Fail("Not authorized.");
        }

        if (request.Id <= 0)
        {
            return IvPeriodCloseResult.Fail("Period is required.");
        }

        if (string.IsNullOrWhiteSpace(request.ReopenReason))
        {
            return IvPeriodCloseResult.Fail("A reopen reason is required.");
        }

        var company = context.CompanyCode!;
        var branch = context.BranchCode!;

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        await new ErpWeb.Core.StockLedger.BranchStockTransactionLock()
            .AcquireAsync(db, company, branch, cancellationToken);

        var header = await db.IvPeriodCloseHdrs
            .FirstOrDefaultAsync(
                x => x.Id == request.Id && x.CompanyCode == company && x.BranchCode == branch,
                cancellationToken);
        if (header is null)
        {
            return IvPeriodCloseResult.Fail("Closed period was not found.");
        }

        if (!string.Equals(header.Status, IvPeriodCloseStatuses.Closed, StringComparison.OrdinalIgnoreCase))
        {
            return IvPeriodCloseResult.Fail("Only a CLOSED period can be reopened.");
        }

        // D8: reopen reverses in strict order — a later period must be reopened first.
        var laterClosed = await db.IvPeriodCloseHdrs.AsNoTracking()
            .AnyAsync(
                x => x.CompanyCode == company && x.BranchCode == branch
                     && x.Status == IvPeriodCloseStatuses.Closed
                     && x.PeriodFrom > header.PeriodTo,
                cancellationToken);
        if (laterClosed)
        {
            return IvPeriodCloseResult.Fail(
                "A later period is still closed. Reopen the later period first.");
        }

        if (!TryApplyRowVersion(db, header, request.RowVersion, out var tokenError))
        {
            return IvPeriodCloseResult.Fail(tokenError!);
        }

        // Stamp the shape of what is about to be withdrawn, THEN delete the derived rows.
        var lineCount = await db.IvPeriodCloseBals
            .Where(x => x.PeriodCloseId == header.Id)
            .CountAsync(cancellationToken);
        var closingValue = await db.IvPeriodCloseBals
            .Where(x => x.PeriodCloseId == header.Id)
            .SumAsync(x => (decimal?)x.ClosingValue, cancellationToken) ?? 0m;

        var lines = await db.IvPeriodCloseBals
            .Where(x => x.PeriodCloseId == header.Id)
            .ToListAsync(cancellationToken);
        db.IvPeriodCloseBals.RemoveRange(lines);

        var now = _currentDate.Now;
        var uid = Truncate(CurrentUserId(), 10);
        header.Status = IvPeriodCloseStatuses.Reopened;
        header.ReopenCount += 1;
        header.ReopenedBy = uid;
        header.ReopenedOn = now;
        header.ReopenReason = TruncateOptional(request.ReopenReason, 250);
        header.LastReopenLineCount = lineCount;
        header.LastReopenClosingValue = closingValue;
        header.ModifiedDate = now;
        header.ModifiedBy = uid;

        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            return IvPeriodCloseResult.Fail(ConcurrencyMessage);
        }

        _logger.LogInformation(
            "Period reopened. Company={Company} Branch={Branch} Period={PeriodFrom:yyyy-MM}..{PeriodTo:yyyy-MM}",
            company, branch, header.PeriodFrom, header.PeriodTo);

        return IvPeriodCloseResult.OkClosed(header.Id);
    }

    // ── Inquiry ───────────────────────────────────────────────────────────────────────────────────

    public async Task<IvPeriodCloseResult> InquiryAsync(int periodCloseId, CancellationToken cancellationToken = default)
    {
        var context = await ResolveAsync(MenuCodes.InventoryPeriodCloseInq, cancellationToken);
        if (!context.Succeeded)
        {
            return IvPeriodCloseResult.Fail(context.Error!);
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var header = await db.IvPeriodCloseHdrs.AsNoTracking()
            .FirstOrDefaultAsync(
                x => x.Id == periodCloseId && x.CompanyCode == context.CompanyCode && x.BranchCode == context.BranchCode,
                cancellationToken);
        if (header is null)
        {
            return IvPeriodCloseResult.Fail("Closed period was not found.");
        }

        var lines = await db.IvPeriodCloseBals.AsNoTracking()
            .Where(x => x.PeriodCloseId == header.Id)
            .OrderBy(x => x.ICode).ThenBy(x => x.WhCode).ThenBy(x => x.LocCode).ThenBy(x => x.LotNo).ThenBy(x => x.IStatus)
            .ToListAsync(cancellationToken);
        var canViewPrice = await _accessRights.CanAsync(context.MenuCode!, PermissionCodes.ViewPrice, cancellationToken);
        var (mappedHeaders, showValues) = await MapHeadersForUserAsync(db, [header], canViewPrice, cancellationToken);
        var mappedHeader = mappedHeaders[0];

        return IvPeriodCloseResult.OkInquiry(new IvPeriodCloseInquiryPage
        {
            Header = mappedHeader,
            Lines = lines.Select(x => MapBal(x, showValues)).ToList()
        });
    }

    public async Task<IvPeriodCloseResult> ListInquiryPeriodsAsync(CancellationToken cancellationToken = default)
    {
        var context = await ResolveAsync(MenuCodes.InventoryPeriodCloseInq, cancellationToken);
        if (!context.Succeeded)
        {
            return IvPeriodCloseResult.Fail(context.Error!);
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var headers = await db.IvPeriodCloseHdrs.AsNoTracking()
            .Where(x => x.CompanyCode == context.CompanyCode && x.BranchCode == context.BranchCode)
            .OrderByDescending(x => x.PeriodFrom)
            .ToListAsync(cancellationToken);
        var canViewPrice = await _accessRights.CanAsync(context.MenuCode!, PermissionCodes.ViewPrice, cancellationToken);
        var (mappedHeaders, _) = await MapHeadersForUserAsync(db, headers, canViewPrice, cancellationToken);

        return IvPeriodCloseResult.OkList(new IvPeriodCloseListPage
        {
            Headers = mappedHeaders,
            Next = new IvPeriodCloseNextPeriod()
        });
    }

    // ── Fixture helpers ──────────────────────────────────────────────────────────────────────────

    private async Task<IvInquiryScopeContext> ResolveAsync(string menuCode, CancellationToken cancellationToken) =>
        await IvInquiryScopeResolver.ResolveAsync(_tenant, _accessRights, menuCode, KnownMenus, cancellationToken);

    private string CurrentUserId() => _tenant.TryBranchScope()?.UserId ?? string.Empty;

    private async Task<IvPeriodCloseDocument> BuildDocumentAsync(
        AppDbContext db,
        IvPeriodCloseHdr header,
        bool canViewPrice,
        CancellationToken cancellationToken)
    {
        var blockingBatches = header.Status == IvPeriodCloseStatuses.Closed
            ? []
            : await db.IvTrxBatches.AsNoTracking()
                .Where(x => x.CompanyCode == header.CompanyCode && x.BranchCode == header.BranchCode
                            && x.BatchStatus == IvBatchStatuses.New
                            && x.DeletedAtUtc == null
                            && x.TrxDtTime >= header.PeriodFrom && x.TrxDtTime < header.PeriodTo.AddDays(1))
                .Select(x => x.BatchNo)
                .OrderBy(x => x)
                .ToListAsync(cancellationToken);

        var lines = await db.IvPeriodCloseBals.AsNoTracking()
            .Where(x => x.PeriodCloseId == header.Id)
            .OrderBy(x => x.ICode).ThenBy(x => x.WhCode).ThenBy(x => x.LocCode).ThenBy(x => x.LotNo).ThenBy(x => x.IStatus)
            .ToListAsync(cancellationToken);
        var (mappedHeaders, showValues) = await MapHeadersForUserAsync(db, [header], canViewPrice, cancellationToken);
        var mappedHeader = mappedHeaders[0];

        return new IvPeriodCloseDocument
        {
            Id = header.Id,
            Header = mappedHeader,
            BlockingNewBatches = blockingBatches
                .Select(x => new IvPeriodClosePrecondition { Code = "NEW_BATCH", Message = $"Batch {x} is unposted and dated inside the period." })
                .ToList(),
            Lines = lines.Select(x => MapBal(x, showValues)).ToList()
        };
    }

    private static async Task<(IReadOnlyList<IvPeriodCloseHeaderRow> Headers, bool ShowValues)> MapHeadersForUserAsync(
        AppDbContext db, IReadOnlyList<IvPeriodCloseHdr> headers, bool canViewPrice, CancellationToken cancellationToken)
    {
        if (canViewPrice)
            return await MapHeadersWithValuationAsync(db, headers, cancellationToken);
        var rows = headers.Select(MapHeader).ToList();
        MaskHeaderValues(rows);
        return (rows, false);
    }

    private static void MaskHeaderValues(IEnumerable<IvPeriodCloseHeaderRow> rows)
    {
        foreach (var row in rows)
        {
            row.TotalOpeningValue = null;
            row.TotalInValue = null;
            row.TotalOutValue = null;
            row.TotalAdjustmentValue = null;
            row.TotalClosingValue = null;
            row.LastReopenClosingValue = null;
        }
    }

    private static async Task<(IReadOnlyList<IvPeriodCloseHeaderRow> Headers, bool ShowValues)> MapHeadersWithValuationAsync(
        AppDbContext db, IReadOnlyList<IvPeriodCloseHdr> headers, CancellationToken cancellationToken)
    {
        var rows = headers.Select(MapHeader).ToList();
        if (headers.Count == 0)
            return (rows, true);

        var company = headers[0].CompanyCode;
        var branch = headers[0].BranchCode;
        if (await StockValuationEpochGuard.HasUnresolvedCrossEpochAsync(db, company, branch, cancellationToken))
        {
            MaskHeaderValues(rows);
            return (rows, false);
        }

        // A month key alone cannot prove the snapshot's date range; only a bound fingerprint can.
        static bool IsClosedMonth(IvPeriodCloseHdr h) =>
            string.Equals(h.Status, IvPeriodCloseStatuses.Closed, StringComparison.OrdinalIgnoreCase)
            && h.PeriodFrom.Day == 1
            && h.PeriodTo.Date == h.PeriodFrom.Date.AddMonths(1).AddDays(-1);
        var periods = headers.Where(IsClosedMonth).Select(h => h.PeriodFrom.ToString("yyyy-MM"))
            .Distinct(StringComparer.Ordinal).ToArray();
        if (periods.Length == 0)
            return (rows, true);

        var activeEpochId = await db.StockLedgerEpochs.AsNoTracking()
            .Where(x => x.CompanyCode == company && x.BranchCode == branch
                        && x.Status == StockLedgerEpochStatuses.Active)
            .Select(x => (long?)x.Id).SingleOrDefaultAsync(cancellationToken);
        if (activeEpochId is null)
            return (rows, true);
        var candidates = await db.StockValuationPeriodSnapshotHdrs.AsNoTracking()
            .Where(x => x.CompanyCode == company && x.BranchCode == branch
                        && x.LedgerEpochId == activeEpochId.Value && x.ValuationStatus == "SEALED"
                        && periods.Contains(x.PeriodKey))
            .Select(x => new { x.Id, x.PeriodKey, x.Revision }).ToListAsync(cancellationToken);
        var latestIds = candidates.GroupBy(x => x.PeriodKey, StringComparer.Ordinal)
            .Select(x => x.OrderByDescending(y => y.Revision).First().Id).ToArray();
        var snapshots = await db.StockValuationPeriodSnapshotHdrs.AsNoTracking()
            .Where(x => latestIds.Contains(x.Id)).Include(x => x.Lines).ToListAsync(cancellationToken);
        var latest = snapshots.ToDictionary(x => x.PeriodKey, StringComparer.Ordinal);
        for (var i = 0; i < headers.Count; i++)
        {
            var header = headers[i];
            if (!IsClosedMonth(header) || !latest.TryGetValue(header.PeriodFrom.ToString("yyyy-MM"), out var snapshot)
                || !string.Equals(snapshot.SourceDataHash,
                    ErpWeb.Core.StockLedger.StockValuationSnapshotBuilder.ComputeBoundSourceDataHash(
                        snapshot, header.PeriodFrom, header.PeriodTo), StringComparison.Ordinal))
                continue;
            rows[i].TotalOpeningValue = snapshot.Lines.Sum(x => x.OpeningValue);
            rows[i].TotalInValue = snapshot.Lines.Sum(x => x.InValue);
            rows[i].TotalOutValue = snapshot.Lines.Sum(x => x.OutValue);
            rows[i].TotalAdjustmentValue = snapshot.Lines.Sum(x => x.AdjustmentValue);
            rows[i].TotalClosingValue = snapshot.Lines.Sum(x => x.ClosingValue);
            rows[i].HasAuthoritativeValuation = true;
        }
        return (rows, true);
    }

    private static IvPeriodCloseHeaderRow MapHeader(IvPeriodCloseHdr h) =>
        new()
        {
            Id = h.Id,
            CompanyCode = h.CompanyCode,
            BranchCode = h.BranchCode,
            PeriodFrom = h.PeriodFrom,
            PeriodTo = h.PeriodTo,
            Status = h.Status,
            ClosedBy = h.ClosedBy,
            ClosedOn = h.ClosedOn,
            ReopenCount = h.ReopenCount,
            ReopenedBy = h.ReopenedBy,
            ReopenedOn = h.ReopenedOn,
            ReopenReason = h.ReopenReason,
            LineCount = h.LineCount,
            SkippedZeroSlices = h.SkippedZeroSlices,
            OpeningAdjustSlices = h.OpeningAdjustSlices,
            CarryForwardMismatchSlices = h.CarryForwardMismatchSlices,
            CurrentBalanceCheckApplies = h.CurrentBalanceCheckApplies,
            CurrentBalanceMismatchSlices = h.CurrentBalanceMismatchSlices,
            TotalOpeningValue = h.TotalOpeningValue,
            TotalInValue = h.TotalInValue,
            TotalOutValue = h.TotalOutValue,
            TotalClosingValue = h.TotalClosingValue,
            LastReopenLineCount = h.LastReopenLineCount,
            LastReopenClosingValue = h.LastReopenClosingValue,
            UnpostedBatchCount = h.UnpostedBatchCount,
            ReconcileFindingCount = h.ReconcileFindingCount,
            Remark = h.Remark,
            RowVersion = h.RowVersion.Length == 0 ? string.Empty : Convert.ToBase64String(h.RowVersion),
            CreatedDate = h.CreatedDate,
            CreatedBy = h.CreatedBy,
            ModifiedDate = h.ModifiedDate,
            ModifiedBy = h.ModifiedBy
        };

    private static IvPeriodCloseBalRow MapBal(IvPeriodCloseBal b, bool canViewPrice) =>
        new()
        {
            Id = b.Id,
            ICode = b.ICode,
            WhCode = b.WhCode,
            LocCode = b.LocCode,
            LotNo = b.LotNo,
            IStatus = b.IStatus,
            OpeningQty = b.OpeningQty,
            OpeningAdjustQty = b.OpeningAdjustQty,
            InQty = b.InQty,
            OutQty = b.OutQty,
            AdjustNetQty = b.AdjustNetQty,
            ClosingQty = b.ClosingQty,
            StdUom = b.StdUom,
            UnitPrice = canViewPrice ? b.UnitPrice : null,
            ClosingValue = canViewPrice ? b.ClosingValue : null,
            LegCount = b.LegCount,
            CarryForwardOk = b.CarryForwardOk,
            CurrentBalanceDelta = b.CurrentBalanceDelta,
            CreatedDate = b.CreatedDate,
            CreatedBy = b.CreatedBy
        };

    private static IvPeriodCloseNextPeriod ComputeNextPeriod(
        IReadOnlyList<IvPeriodCloseHdr> headers,
        DateTime today)
    {
        var closed = headers
            .Where(x => string.Equals(x.Status, IvPeriodCloseStatuses.Closed, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (closed.Count > 0)
        {
            var last = closed.MaxBy(x => x.PeriodTo)!;
            var from = last.PeriodTo.AddDays(1);
            return new IvPeriodCloseNextPeriod
            {
                PeriodFrom = from,
                PeriodTo = EndOfMonth(from),
                HasPriorClose = true
            };
        }

        // No prior close: suggest the previous complete month (a partial month cannot be closed, D7).
        var firstOfThisMonth = new DateTime(today.Year, today.Month, 1);
        var periodTo = firstOfThisMonth.AddDays(-1);
        return new IvPeriodCloseNextPeriod
        {
            PeriodFrom = new DateTime(periodTo.Year, periodTo.Month, 1),
            PeriodTo = periodTo,
            HasPriorClose = false
        };
    }

    private static DateTime EndOfMonth(DateTime date) =>
        new(date.Year, date.Month, DateTime.DaysInMonth(date.Year, date.Month));

    private static string FormatBatchList(IReadOnlyList<int> batchNos) =>
        batchNos.Count <= 5
            ? string.Join(", ", batchNos)
            : $"{string.Join(", ", batchNos.Take(5))}, … (+{batchNos.Count - 5} more)";

    private static string FormatD11Refusal(IReadOnlyList<IvPeriodCloseSnapshotLine> mismatches)
    {
        var named = mismatches.Take(5).Select(m => m.Slice.ToString());
        var tail = mismatches.Count > 5 ? $" (+{mismatches.Count - 5} more)" : string.Empty;
        return "Cannot close: the pile and the ledger disagree on "
            + $"{mismatches.Count} slice(s) — {string.Join("; ", named)}{tail}. "
            + "Investigate the reconciliation findings before closing.";
    }

    private static bool TryApplyRowVersion(
        AppDbContext db,
        IvPeriodCloseHdr header,
        string? token,
        out string? error)
    {
        error = null;
        if (token is null)
        {
            error = "Concurrency token is missing. Reload and try again.";
            return false;
        }

        byte[] bytes;
        try
        {
            bytes = token.Length == 0 ? [] : Convert.FromBase64String(token);
        }
        catch (FormatException)
        {
            error = "Concurrency token is invalid. Reload and try again.";
            return false;
        }

        db.Entry(header).Property(h => h.RowVersion).OriginalValue = bytes;
        return true;
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

    private static string? TruncateOptional(string? value, int maxLength) =>
        string.IsNullOrEmpty(value) ? null
        : value.Length <= maxLength ? value
        : value[..maxLength];

    private static async Task<string?> AppendQuantityPeriodSnapshotAsync(
        AppDbContext db,
        string company,
        string branch,
        DateTime periodFrom,
        DateTime periodTo,
        IvPeriodCloseSnapshotResult snapshot,
        string userId,
        CancellationToken cancellationToken)
    {
        if (await StockValuationEpochGuard.HasUnresolvedCrossEpochAsync(db, company, branch, cancellationToken))
            return $"Cannot close: {StockValuationEpochGuard.UnresolvedMessage}";

        var epoch = await db.StockLedgerEpochs.AsNoTracking()
            .SingleOrDefaultAsync(x =>
                x.CompanyCode == company
                && x.BranchCode == branch
                && x.Status == StockLedgerEpochStatuses.Active,
                cancellationToken);
        if (epoch is null)
            return null;

        var periodKey = periodFrom.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture);
        var revision = 1 + (await db.StockPeriodSnapshotHdrs
            .Where(x => x.CompanyCode == company && x.BranchCode == branch && x.PeriodKey == periodKey)
            .Select(x => (int?)x.Revision)
            .MaxAsync(cancellationToken) ?? 0);
        var watermark = await db.StockPostings
            .Where(x => x.CompanyCode == company
                && x.BranchCode == branch
                && x.LedgerEpochId == epoch.Id
                && x.SealedAtUtc != null)
            .Select(x => (long?)x.PostingSequence)
            .MaxAsync(cancellationToken) ?? 0L;

        var productionBalances = await db.ProductionBalLots.AsNoTracking()
            .Where(x => x.CompanyCode == company && x.BranchCode == branch)
            .OrderBy(x => x.Uid)
            .Select(x => new { x.Uid, x.ItemCode, x.BaseUom, x.BaseQty,
                x.FirstReceiptEffectiveAt, x.LastStockEventEffectiveAt, x.LastMovementDate })
            .ToListAsync(cancellationToken);

        // Current pools can already include movements from a later open month. Reconstruct
        // those pools from their sealed movements at this period's actual end, including
        // pools that have since been fully depleted. An output reversal may retain the
        // original MovementDate, so V2 StockPosting.EffectiveAt is the date authority.
        var endExclusive = periodTo.Date.AddDays(1);
        var laterMovementPools = await (
            from movement in db.ProductionBalLotMovements.AsNoTracking()
            join pool in db.ProductionBalLots.AsNoTracking() on movement.ProductionBalLotId equals pool.Uid
            join posting in db.StockPostings.AsNoTracking() on movement.StockPostingId equals (long?)posting.Id into postings
            from posting in postings.DefaultIfEmpty()
            where pool.CompanyCode == company && pool.BranchCode == branch
                && (movement.MovementDate >= endExclusive || (posting != null && posting.EffectiveAt >= endExclusive))
            select movement.ProductionBalLotId).Distinct().ToArrayAsync(cancellationToken);
        var affectedPoolIds = laterMovementPools.Concat(productionBalances
                .Where(x => x.FirstReceiptEffectiveAt >= endExclusive
                    || x.LastStockEventEffectiveAt >= endExclusive || x.LastMovementDate >= endExclusive)
                .Select(x => x.Uid))
            .Distinct().ToArray();
        var affectedMovements = affectedPoolIds.Length == 0
            ? []
            : await (from movement in db.ProductionBalLotMovements.AsNoTracking()
                     join posting in db.StockPostings.AsNoTracking() on movement.StockPostingId equals (long?)posting.Id into postings
                     from posting in postings.DefaultIfEmpty()
                     where affectedPoolIds.Contains(movement.ProductionBalLotId)
                     select new { Movement = movement, Posting = posting }).ToListAsync(cancellationToken);
        var movementsByPool = affectedMovements.ToLookup(x => x.Movement.ProductionBalLotId);
        var affected = affectedPoolIds.ToHashSet();
        var productionAtClose = new Dictionary<long, decimal>();
        foreach (var balance in productionBalances)
        {
            var quantity = IvQty.Round(balance.BaseQty);
            if (affected.Contains(balance.Uid))
            {
                var movements = movementsByPool[balance.Uid].ToArray();
                if (movements.Length == 0 || movements.Any(x =>
                        x.Movement.LedgerVersion != 2 || x.Movement.LedgerEpochId != epoch.Id
                        || x.Posting is null || x.Posting.SealedAtUtc is null
                        || x.Posting.LedgerEpochId != epoch.Id || x.Posting.PostingSequence > watermark
                        || x.Posting.CompanyCode != company || x.Posting.BranchCode != branch
                        || x.Movement.CompanyCode != company || x.Movement.BranchCode != branch
                        || !string.Equals(x.Movement.ItemCode, balance.ItemCode, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(x.Movement.BaseUom, balance.BaseUom, StringComparison.OrdinalIgnoreCase)
                        || x.Movement.BaseQty < 0m))
                    return $"Cannot close: Production pool {balance.Uid} has incomplete movement evidence.";

                decimal signedCurrent;
                try
                {
                    signedCurrent = IvQty.Round(movements.Sum(x => ProductionBalLotSignedQty.SignedBaseQty(
                        x.Movement.MovementType, x.Movement.BaseQty)));
                    quantity = IvQty.Round(movements.Where(x => x.Posting!.EffectiveAt < endExclusive)
                        .Sum(x => ProductionBalLotSignedQty.SignedBaseQty(x.Movement.MovementType, x.Movement.BaseQty)));
                }
                catch (ArgumentOutOfRangeException)
                {
                    return $"Cannot close: Production pool {balance.Uid} has an unknown movement type.";
                }
                if (signedCurrent != IvQty.Round(balance.BaseQty) || quantity < 0m)
                    return $"Cannot close: Production pool {balance.Uid} does not reconcile to its movement history.";
            }
            productionAtClose.Add(balance.Uid, quantity);
        }

        // A pool that claims verified costing must still agree with its live value and quantity.
        // Reconstructed later-only pools are excluded; missing/unvalued projections remain unchanged.
        var verifiedPools = await (
            from valuation in db.ProductionPoolValuationRows.AsNoTracking()
            join lot in db.ProductionBalLots.AsNoTracking() on valuation.ProductionBalLotId equals lot.Uid
            where lot.CompanyCode == company && lot.BranchCode == branch
                && valuation.Status == ProductionPoolValuationService.Verified
            select new { Lot = lot, Valuation = valuation }).ToListAsync(cancellationToken);
        var poolsToCheck = new List<(ProductionBalLot Lot, ProductionPoolValuation Valuation)>();
        foreach (var pool in verifiedPools)
        {
            var closingQty = productionAtClose.GetValueOrDefault(pool.Lot.Uid);
            if (closingQty <= 0m && affected.Contains(pool.Lot.Uid))
                continue; // Complete later-movement evidence proves the pool was absent at close.
            if (closingQty <= 0m && pool.Lot.BaseQty == 0m && pool.Lot.TotalCost == 0m
                && pool.Valuation.TrackedBaseQty == 0m && pool.Valuation.TrackedValue == 0m)
                continue;
            if (ProductionCostReadiness.PoolValuationError(pool.Lot, pool.Valuation) is { } costError)
                return $"Cannot close: {costError}";
            poolsToCheck.Add((pool.Lot, pool.Valuation));
        }
        var movementValueError = await ProductionPoolMovementValueErrorAsync(
            db, company, branch, epoch.Id, watermark, poolsToCheck, cancellationToken);
        if (movementValueError is not null)
            return movementValueError;

        var header = new StockPeriodSnapshotHdr
        {
            CompanyCode = company,
            BranchCode = branch,
            LedgerEpochId = epoch.Id,
            PeriodKey = periodKey,
            Revision = revision,
            PostingSequenceWatermark = watermark,
            QuantityStatus = "SEALED",
            CreatedAtUtc = DateTime.UtcNow,
            CreatedBy = userId
        };
        foreach (var line in snapshot.Lines)
        {
            header.Lines.Add(new StockPeriodSnapshotLine
            {
                LedgerArea = "INVENTORY",
                StockIdentity = $"{line.Slice.ICode}|{line.Slice.WhCode}|{line.Slice.LocCode}|{line.Slice.LotNo}|{line.Slice.IStatus}",
                ItemCode = line.Slice.ICode,
                BaseUom = line.StdUom ?? string.Empty,
                BaseQty = line.ClosingQty
            });
        }

        foreach (var balance in productionBalances.Where(x => productionAtClose[x.Uid] > 0m))
        {
            header.Lines.Add(new StockPeriodSnapshotLine
            {
                LedgerArea = "PRODUCTION",
                StockIdentity = balance.Uid.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ItemCode = balance.ItemCode,
                BaseUom = balance.BaseUom,
                BaseQty = productionAtClose[balance.Uid]
            });
        }

        header.SourceDataHash = StockPostingFingerprint.Hash(StockPostingFingerprint.Canonicalize(
            System.Text.Json.JsonSerializer.Serialize(new
            {
                company, branch, periodKey, revision, watermark,
                lines = header.Lines.OrderBy(x => x.LedgerArea, StringComparer.Ordinal)
                    .ThenBy(x => x.StockIdentity, StringComparer.Ordinal)
                    .Select(x => new { x.LedgerArea, x.StockIdentity, x.ItemCode, x.BaseUom, x.BaseQty })
                    .ToArray()
            })));

        db.StockPeriodSnapshotHdrs.Add(header);
        return null;
    }

    private static async Task<string?> ProductionPoolMovementValueErrorAsync(
        AppDbContext db, string company, string branch, long epochId, long watermark,
        IReadOnlyCollection<(ProductionBalLot Lot, ProductionPoolValuation Valuation)> pools,
        CancellationToken cancellationToken)
    {
        if (pools.Count == 0)
            return null;

        var poolIds = pools.Select(x => x.Lot.Uid).ToArray();
        var rows = await (
            from movement in db.ProductionBalLotMovements.AsNoTracking()
            join evidence in db.ProductionValuationEvidenceRows.AsNoTracking()
                on movement.Uid equals evidence.MovementId into evidenceRows
            from evidence in evidenceRows.DefaultIfEmpty()
            join posting in db.StockPostings.AsNoTracking()
                on movement.StockPostingId equals (long?)posting.Id into postingRows
            from posting in postingRows.DefaultIfEmpty()
            where poolIds.Contains(movement.ProductionBalLotId)
            select new { Movement = movement, Evidence = evidence, Posting = posting })
            .ToListAsync(cancellationToken);
        var byPool = rows.ToLookup(x => x.Movement.ProductionBalLotId);
        var candidates = new List<(long PoolId, decimal Value, ProductionBalLotMovement[] Movements)>();

        foreach (var (lot, valuation) in pools)
        {
            var history = byPool[lot.Uid].ToArray();
            // Older pools can lack movement evidence. Do not treat their current
            // quantity as proof that the available value history is complete.
            if (history.Length == 0 || history.Any(x => x.Evidence is null
                    || x.Evidence.ProductionBalLotId != lot.Uid || x.Evidence.Generation <= 0))
                continue;
            var generation = history.Where(x => x.Evidence!.Generation == valuation.Generation).ToArray();
            if (generation.Length == 0 || generation.Any(x =>
                    x.Evidence!.Status != ProductionPoolValuationService.Verified
                    || x.Movement.ValuationStatus != ProductionPoolValuationService.Verified
                    || x.Movement.LedgerVersion != 2 || x.Movement.LedgerEpochId != epochId
                    || x.Movement.CompanyCode != company || x.Movement.BranchCode != branch
                    || !string.Equals(x.Movement.ItemCode, lot.ItemCode, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(x.Movement.BaseUom, lot.BaseUom, StringComparison.OrdinalIgnoreCase)
                    || x.Movement.BaseQty <= 0m || x.Movement.TotalCost < 0m
                    || x.Posting is null || x.Posting.SealedAtUtc is null
                    || x.Posting.CompanyCode != company || x.Posting.BranchCode != branch
                    || x.Posting.LedgerEpochId != epochId || x.Posting.PostingSequence <= 0
                    || x.Posting.PostingSequence > watermark))
                continue;

            decimal quantity;
            try
            {
                quantity = IvQty.Round(generation.Sum(x => ProductionBalLotSignedQty.SignedBaseQty(
                    x.Movement.MovementType, x.Movement.BaseQty)));
            }
            catch (ArgumentOutOfRangeException)
            {
                continue; // Unrecognized or incomplete evidence is outside this comparison.
            }
            if (quantity != IvQty.Round(valuation.TrackedBaseQty))
                continue;
            candidates.Add((lot.Uid, valuation.TrackedValue, generation.Select(x => x.Movement).ToArray()));
        }

        if (candidates.Count == 0)
            return null;
        IReadOnlyDictionary<long, ProductionEffectiveCost> costs;
        try
        {
            costs = await ProductionReplayEffectiveCostReader.ReadAsync(db, company, branch,
                candidates.SelectMany(x => x.Movements).Select(x => x.Uid).ToArray(), cancellationToken);
        }
        catch (StockLedgerException error)
        {
            return $"Cannot close: Production movement cost evidence is invalid. {error.Message}";
        }
        foreach (var candidate in candidates)
        {
            var movementValue = StockLedgerPrecision.Money(candidate.Movements.Sum(m =>
                ProductionBalLotSignedQty.SignedBaseQty(m.MovementType, costs[m.Uid].TotalCost)));
            if (movementValue != candidate.Value)
                return $"Cannot close: Production pool {candidate.PoolId} value does not reconcile to sealed movement costs.";
        }
        return null;
    }
}
