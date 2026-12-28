using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Services;
using ErpWeb.Model.Data;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Purchase;

public sealed class PoCjReportService : IPoCjReportService
{
    public const int MaxPageSize = 100;
    public const int MaxExportRows = 10_000;

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IInventoryTenantContext _tenant;
    private readonly IAccessRightService _accessRights;
    private readonly ICurrentDateService _dates;
    private readonly IInventoryAsOfStockService _asOfStock;

    public PoCjReportService(
        IDbContextFactory<AppDbContext> dbFactory,
        IInventoryTenantContext tenant,
        IAccessRightService accessRights,
        ICurrentDateService dates,
        IInventoryAsOfStockService asOfStock)
    {
        _dbFactory = dbFactory;
        _tenant = tenant;
        _accessRights = accessRights;
        _dates = dates;
        _asOfStock = asOfStock;
    }

    public async Task<PoCjOperationResult<IReadOnlyList<PoCjListRow>>> ListCertificatesForPickerAsync(
        CancellationToken cancellationToken = default)
    {
        var scope = _tenant.TryBranchScope();
        if (scope is null)
        {
            return PoCjOperationResult<IReadOnlyList<PoCjListRow>>.Fail("Invalid company or branch context.");
        }

        if (!await CanAccessReportAsync(cancellationToken))
        {
            return PoCjOperationResult<IReadOnlyList<PoCjListRow>>.Fail("Not authorized.", PoCjErrorKind.Authorization);
        }

        var today = _dates.Today.Date;
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var raw = await db.PoCjs.AsNoTracking()
            .Where(x => x.CompanyCode == scope.CompanyCode && x.BranchCode == scope.BranchCode)
            .OrderByDescending(x => x.IsActive)
            .ThenByDescending(x => x.CjDtTo)
            .ThenBy(x => x.CjNo)
            .ThenBy(x => x.RelNo)
            .Select(x => new
            {
                x.CjNo,
                x.RelNo,
                x.ScheduleCode,
                x.CjDtFrom,
                x.CjDtTo,
                x.CjOrderQty,
                x.CjBalQty,
                ItemCount = x.Details.Count,
                x.IsActive,
                x.Remark
            })
            .ToListAsync(cancellationToken);

        var list = raw.Select(h =>
        {
            var consumed = Math.Max(0m, PoOrderCalc.RoundQty(h.CjOrderQty - h.CjBalQty));
            return new PoCjListRow
            {
                CjNo = h.CjNo,
                RelNo = h.RelNo,
                ScheduleCode = PoCjScheduleCodes.TryNormalize(h.ScheduleCode, out var sc) ? sc : PoCjScheduleCodes.C1,
                CjDtFrom = h.CjDtFrom,
                CjDtTo = h.CjDtTo,
                CjOrderQty = h.CjOrderQty,
                CjConsumedQty = consumed,
                CjBalQty = h.CjBalQty,
                UsagePct = PoCjRules.ComputeUsagePercent(h.CjOrderQty, consumed),
                ItemCount = h.ItemCount,
                IsActive = h.IsActive,
                ExpiryState = PoCjRules.EvaluateExpiryState(h.IsActive, h.CjDtFrom, h.CjDtTo, h.CjOrderQty, h.CjBalQty, today),
                Remark = h.Remark
            };
        }).ToList();

        return PoCjOperationResult<IReadOnlyList<PoCjListRow>>.Ok(list);
    }

    public async Task<PoCjOperationResult<PoCjQuotaSummaryPage>> GetQuotaSummaryAsync(
        PoCjQuotaFilter filter,
        CancellationToken cancellationToken = default)
    {
        var scope = _tenant.TryBranchScope();
        if (scope is null)
        {
            return PoCjOperationResult<PoCjQuotaSummaryPage>.Fail("Invalid company or branch context.");
        }

        if (!await CanAccessReportAsync(cancellationToken))
        {
            return PoCjOperationResult<PoCjQuotaSummaryPage>.Fail("Not authorized.", PoCjErrorKind.Authorization);
        }

        filter ??= new PoCjQuotaFilter();
        var skip = Math.Max(0, filter.Skip);
        var take = Math.Clamp(filter.Take <= 0 ? 50 : filter.Take, 1, MaxPageSize);
        var canViewCost = await CanViewCostAsync(cancellationToken);

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var allLines = await LoadAllQuotaLinesAsync(db, scope.CompanyCode, scope.BranchCode, _dates.Today.Date, cancellationToken);

        var certStates = allLines
            .GroupBy(x => $"{x.CjNo}|{x.RelNo}", StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        var activeCerts = certStates.Count(x => x.IsActive && x.ExpiryState != PoCjExpiryStates.Expired);
        var expiringCerts = certStates.Count(x => x.ExpiryState == PoCjExpiryStates.Expiring);
        var lowQuotaLines = allLines.Count(x => x.IsActive && x.ExpiryState is PoCjExpiryStates.LowQuota or PoCjExpiryStates.Depleted);
        var overRecvLines = allLines.Count(x => x.OverReceivedWarning);

        var filtered = ApplyQuotaFilter(allLines, filter);
        var paged = filtered
            .Skip(skip)
            .Take(take)
            .ToList();

        return PoCjOperationResult<PoCjQuotaSummaryPage>.Ok(new PoCjQuotaSummaryPage
        {
            ActiveCertificates = activeCerts,
            ExpiringWithin30Days = expiringCerts,
            LowQuotaLines = lowQuotaLines,
            OverReceivedLines = overRecvLines,
            CanViewCost = canViewCost,
            TotalCount = filtered.Count,
            Rows = paged
        });
    }

    public async Task<PoCjOperationResult<byte[]>> ExportQuotaSummaryExcelAsync(
        PoCjQuotaFilter filter,
        CancellationToken cancellationToken = default)
    {
        var scope = _tenant.TryBranchScope();
        if (scope is null)
        {
            return PoCjOperationResult<byte[]>.Fail("Invalid company or branch context.");
        }

        if (!await CanExportReportAsync(cancellationToken))
        {
            return PoCjOperationResult<byte[]>.Fail("Not authorized.", PoCjErrorKind.Authorization);
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var companyName = await ResolveCompanyDisplayNameAsync(db, scope.CompanyCode, cancellationToken);
        var allLines = await LoadAllQuotaLinesAsync(db, scope.CompanyCode, scope.BranchCode, _dates.Today.Date, cancellationToken);
        var filtered = ApplyQuotaFilter(allLines, filter ?? new PoCjQuotaFilter())
            .Take(MaxExportRows)
            .ToList();

        var bytes = PoCjReportWorkbookBuilder.BuildQuotaSummary(filtered, companyName, _dates.Now);
        return PoCjOperationResult<byte[]>.Ok(bytes);
    }

    public async Task<PoCjOperationResult<PoCjStatementResult>> GetStatementAsync(
        PoCjStatementFilter filter,
        CancellationToken cancellationToken = default)
    {
        var scope = _tenant.TryBranchScope();
        if (scope is null)
        {
            return PoCjOperationResult<PoCjStatementResult>.Fail("Invalid company or branch context.");
        }

        if (!await CanAccessReportAsync(cancellationToken))
        {
            return PoCjOperationResult<PoCjStatementResult>.Fail("Not authorized.", PoCjErrorKind.Authorization);
        }

        return await BuildStatementCoreAsync(scope.CompanyCode, scope.BranchCode, scope.UserId, filter, cancellationToken);
    }

    public async Task<PoCjOperationResult<byte[]>> ExportJadualC01ExcelAsync(
        PoCjStatementFilter filter,
        CancellationToken cancellationToken = default)
    {
        var scope = _tenant.TryBranchScope();
        if (scope is null)
        {
            return PoCjOperationResult<byte[]>.Fail("Invalid company or branch context.");
        }

        if (!await CanExportReportAsync(cancellationToken))
        {
            return PoCjOperationResult<byte[]>.Fail("Not authorized.", PoCjErrorKind.Authorization);
        }

        var statement = await BuildStatementCoreAsync(scope.CompanyCode, scope.BranchCode, scope.UserId, filter, cancellationToken);
        if (!statement.Succeeded || statement.Value is null)
        {
            return PoCjOperationResult<byte[]>.Fail(statement.ErrorMessage ?? "Unable to generate report.", statement.ErrorKind);
        }

        return PoCjOperationResult<byte[]>.Ok(PoCjReportWorkbookBuilder.BuildJadualC01(statement.Value));
    }

    public async Task<PoCjOperationResult<byte[]>> ExportClassicCj5ExcelAsync(
        PoCjStatementFilter filter,
        CancellationToken cancellationToken = default)
    {
        var scope = _tenant.TryBranchScope();
        if (scope is null)
        {
            return PoCjOperationResult<byte[]>.Fail("Invalid company or branch context.");
        }

        if (!await CanExportReportAsync(cancellationToken))
        {
            return PoCjOperationResult<byte[]>.Fail("Not authorized.", PoCjErrorKind.Authorization);
        }

        var statement = await BuildStatementCoreAsync(scope.CompanyCode, scope.BranchCode, scope.UserId, filter, cancellationToken);
        if (!statement.Succeeded || statement.Value is null)
        {
            return PoCjOperationResult<byte[]>.Fail(statement.ErrorMessage ?? "Unable to generate report.", statement.ErrorKind);
        }

        return PoCjOperationResult<byte[]>.Ok(PoCjReportWorkbookBuilder.BuildClassicCj5(statement.Value));
    }

    private async Task<PoCjOperationResult<PoCjStatementResult>> BuildStatementCoreAsync(
        string companyCode,
        string branchCode,
        string? userId,
        PoCjStatementFilter? filter,
        CancellationToken cancellationToken)
    {
        if (filter is null || string.IsNullOrWhiteSpace(filter.CjNo))
        {
            return PoCjOperationResult<PoCjStatementResult>.Fail(
                "Please select a CJ5 / Schedule C exemption certificate.",
                PoCjErrorKind.Validation);
        }

        var cjNo = PoCjRules.NormalizeCjNo(filter.CjNo);
        var relNo = filter.RelNo > 0 ? filter.RelNo : 1;
        var canViewCost = await CanViewCostAsync(cancellationToken);

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var cert = await db.PoCjs.AsNoTracking()
            .Include(x => x.Details)
            .FirstOrDefaultAsync(
                x => x.CompanyCode == companyCode
                    && x.BranchCode == branchCode
                    && x.CjNo == cjNo
                    && x.RelNo == relNo,
                cancellationToken);
        if (cert is null)
        {
            return PoCjOperationResult<PoCjStatementResult>.Fail(
                $"Certificate '{cjNo}' (Release {relNo}) was not found.",
                PoCjErrorKind.NotFound);
        }

        var company = await db.Companies.AsNoTracking()
            .FirstOrDefaultAsync(x => x.CompanyCode == companyCode, cancellationToken);
        var companyName = !string.IsNullOrWhiteSpace(company?.LegalName)
            ? company.LegalName.Trim()
            : !string.IsNullOrWhiteSpace(company?.CompanyName)
                ? company.CompanyName.Trim()
                : companyCode;
        var companyAddress = FormatCompanyAddress(company);

        var periodFrom = (filter.DateFrom ?? cert.CjDtFrom ?? _dates.Today.AddMonths(-3)).Date;
        var periodTo = (filter.DateTo ?? cert.CjDtTo ?? _dates.Today).Date;
        if (periodFrom > periodTo)
        {
            return PoCjOperationResult<PoCjStatementResult>.Fail(
                "Report start date cannot be later than end date.",
                PoCjErrorKind.Validation);
        }

        var selectedCodesFilter = (filter.ICodes ?? [])
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var certLines = cert.Details
            .Where(d => !string.IsNullOrWhiteSpace(d.ICode)
                && (selectedCodesFilter.Count == 0 || selectedCodesFilter.Contains(d.ICode!.Trim())))
            .OrderBy(d => d.Line)
            .ToList();

        var itemCodes = certLines.Select(d => d.ICode!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var stockByCode = itemCodes.Count == 0
            ? new Dictionary<string, (string? StdUom, string? HsCode, decimal UnitCost)>(StringComparer.OrdinalIgnoreCase)
            : (await db.IvStockMasters.AsNoTracking()
                .Where(x => x.CompanyCode == companyCode && itemCodes.Contains(x.ICode))
                .Select(x => new { x.ICode, x.StdUom, x.HsCode, x.PurchasePrice })
                .ToListAsync(cancellationToken))
                .ToDictionary(
                    x => x.ICode,
                    x => (x.StdUom, x.HsCode, UnitCost: x.PurchasePrice ?? 0m),
                    StringComparer.OrdinalIgnoreCase);

        // 1. Reconstruct physical Opening & Closing Stock per item via IInventoryAsOfStockService
        var balLocs = itemCodes.Count == 0
            ? []
            : await db.IvBalLocs.AsNoTracking()
                .Where(x => x.CompanyCode == companyCode && x.BranchCode == branchCode && itemCodes.Contains(x.ICode))
                .Select(x => new { x.Id, x.ICode })
                .ToListAsync(cancellationToken);

        var balIds = balLocs.Select(x => x.Id).ToArray();
        var openingAsOf = await _asOfStock.GetAsync(
            db, companyCode, branchCode, balIds, periodFrom.AddTicks(-1), cancellationToken);
        var closingAsOf = await _asOfStock.GetAsync(
            db, companyCode, branchCode, balIds, periodTo.AddDays(1).AddTicks(-1), cancellationToken);

        var openingByItem = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var closingByItem = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in balLocs)
        {
            if (openingAsOf.TryGetValue(b.Id, out var openSnap))
            {
                openingByItem[b.ICode] = PoOrderCalc.RoundQty(openingByItem.GetValueOrDefault(b.ICode) + openSnap.AsOfBaseQty);
            }

            if (closingAsOf.TryGetValue(b.Id, out var closeSnap))
            {
                closingByItem[b.ICode] = PoOrderCalc.RoundQty(closingByItem.GetValueOrDefault(b.ICode) + closeSnap.AsOfBaseQty);
            }
        }

        // 2. Load active (non-reversed) posted inventory movements in [periodFrom, periodTo] for Mfg / Scrap / Other usage
        var exclusiveEnd = periodTo.AddDays(1);
        var periodHistories = itemCodes.Count == 0
            ? []
            : await db.IvTrxHistories.AsNoTracking()
                .Where(h => h.CompanyCode == companyCode
                    && h.BranchCode == branchCode
                    && itemCodes.Contains(h.ICode)
                    && h.TrxDtTime >= periodFrom
                    && h.TrxDtTime < exclusiveEnd
                    && h.BatchStatus != IvBatchStatuses.Cancelled
                    && (h.EntryRole == null || h.EntryRole == "ORIGINAL"))
                .Select(h => new
                {
                    h.Id,
                    h.ICode,
                    h.TrxType,
                    h.FrStdQty,
                    h.ToStdQty,
                    h.CostPrice,
                    h.Cost
                })
                .ToListAsync(cancellationToken);

        var periodHistoryIds = periodHistories.Select(h => h.Id).ToArray();
        var reversedIds = periodHistoryIds.Length == 0
            ? new HashSet<int>()
            : (await db.IvTrxHistories.AsNoTracking()
                .Where(r => r.CompanyCode == companyCode
                    && r.BranchCode == branchCode
                    && r.EntryRole == "REVERSAL"
                    && r.ReversesHistoryId.HasValue
                    && periodHistoryIds.Contains(r.ReversesHistoryId.Value))
                .Select(r => r.ReversesHistoryId!.Value)
                .ToListAsync(cancellationToken))
                .ToHashSet();

        var mfgQtyByItem = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var mfgValByItem = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var scrapQtyByItem = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var scrapValByItem = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var otherQtyByItem = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var otherValByItem = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var latestUnitCostByItem = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);

        foreach (var h in periodHistories)
        {
            if (reversedIds.Contains(h.Id))
            {
                continue;
            }

            var unitCost = h.CostPrice ?? (stockByCode.TryGetValue(h.ICode, out var st) ? st.UnitCost : 0m);
            if (unitCost > 0m)
            {
                latestUnitCostByItem[h.ICode] = unitCost;
            }

            switch (h.TrxType.Trim().ToUpperInvariant())
            {
                case IvTrxTypes.IssueToProduction:
                {
                    var q = h.FrStdQty ?? 0m;
                    mfgQtyByItem[h.ICode] = PoOrderCalc.RoundQty(mfgQtyByItem.GetValueOrDefault(h.ICode) + q);
                    mfgValByItem[h.ICode] = decimal.Round(mfgValByItem.GetValueOrDefault(h.ICode) + (h.Cost ?? (q * unitCost)), 2, MidpointRounding.AwayFromZero);
                    break;
                }
                case IvTrxTypes.ProductionStockReturn:
                {
                    var q = h.ToStdQty ?? 0m;
                    mfgQtyByItem[h.ICode] = Math.Max(0m, PoOrderCalc.RoundQty(mfgQtyByItem.GetValueOrDefault(h.ICode) - q));
                    mfgValByItem[h.ICode] = Math.Max(0m, decimal.Round(mfgValByItem.GetValueOrDefault(h.ICode) - (h.Cost ?? (q * unitCost)), 2, MidpointRounding.AwayFromZero));
                    break;
                }
                case IvTrxTypes.Scrap:
                {
                    var q = h.FrStdQty ?? 0m;
                    scrapQtyByItem[h.ICode] = PoOrderCalc.RoundQty(scrapQtyByItem.GetValueOrDefault(h.ICode) + q);
                    scrapValByItem[h.ICode] = decimal.Round(scrapValByItem.GetValueOrDefault(h.ICode) + (h.Cost ?? (q * unitCost)), 2, MidpointRounding.AwayFromZero);
                    break;
                }
                case IvTrxTypes.MiscellaneousIssue:
                case IvTrxTypes.SalesOut:
                {
                    var q = h.FrStdQty ?? 0m;
                    otherQtyByItem[h.ICode] = PoOrderCalc.RoundQty(otherQtyByItem.GetValueOrDefault(h.ICode) + q);
                    otherValByItem[h.ICode] = decimal.Round(otherValByItem.GetValueOrDefault(h.ICode) + (h.Cost ?? (q * unitCost)), 2, MidpointRounding.AwayFromZero);
                    break;
                }
                case IvTrxTypes.StockAdjustment:
                {
                    var netOut = (h.FrStdQty ?? 0m) - (h.ToStdQty ?? 0m);
                    if (netOut > 0m)
                    {
                        otherQtyByItem[h.ICode] = PoOrderCalc.RoundQty(otherQtyByItem.GetValueOrDefault(h.ICode) + netOut);
                        otherValByItem[h.ICode] = decimal.Round(otherValByItem.GetValueOrDefault(h.ICode) + (netOut * unitCost), 2, MidpointRounding.AwayFromZero);
                    }
                    break;
                }
            }
        }

        // 3. Load PO lines + Supplier SST info + Posted GRNs + Posted Purchase Invoices linked to this CJ5 certificate
        var poDetails = await db.PoOrderDetails.AsNoTracking()
            .Where(d => d.CompanyCode == companyCode
                && d.BranchCode == branchCode
                && d.CjNo == cjNo
                && d.CjRelNo == relNo
                && d.Order.Status != PoOrderStatuses.Cancelled
                && (selectedCodesFilter.Count == 0 || (d.ICode != null && selectedCodesFilter.Contains(d.ICode))))
            .OrderBy(d => d.Order.PoDate)
            .ThenBy(d => d.PoNo)
            .ThenBy(d => d.Line)
            .Select(d => new
            {
                d.PoNo,
                d.PoRelNo,
                d.Line,
                d.ICode,
                d.IDesc,
                d.PoQty,
                d.PoPurQty,
                d.PackSz,
                d.StdUom,
                d.PoUnitPrice,
                d.NetAmount,
                d.RecvQty,
                d.ReturnQty,
                d.BalanceQty,
                d.Order.PoDate,
                d.Order.VendCode,
                d.Order.VendName,
                d.Order.CurCode,
                d.Order.Status
            })
            .ToListAsync(cancellationToken);

        var vendCodes = poDetails
            .Where(x => !string.IsNullOrWhiteSpace(x.VendCode))
            .Select(x => x.VendCode!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var suppSstByVendor = vendCodes.Count == 0
            ? new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            : (await db.PoSuppliers.AsNoTracking()
                .Where(s => s.CompanyCode == companyCode && s.BranchCode == branchCode && vendCodes.Contains(s.SuppCode))
                .Select(s => new { s.SuppCode, s.GstregNo })
                .ToListAsync(cancellationToken))
                .ToDictionary(s => s.SuppCode, s => s.GstregNo, StringComparer.OrdinalIgnoreCase);

        var poNos = poDetails.Select(x => x.PoNo).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        var grReceipts = poNos.Count == 0
            ? []
            : await (
                from d in db.IvTrxBatchDetails.AsNoTracking()
                join b in db.IvTrxBatches.AsNoTracking() on d.BatchId equals b.Id
                where b.CompanyCode == companyCode
                    && b.BranchCode == branchCode
                    && b.BatchStatus == IvBatchStatuses.Posted
                    && !b.DeletedAtUtc.HasValue
                    && (b.TrxType == IvTrxTypes.GoodsReceive || b.TrxType == IvTrxTypes.NonStockGoodsReceive)
                    && d.PoNo != null
                    && poNos.Contains(d.PoNo)
                orderby b.TrxDtTime, b.BatchNo, d.TrxLineNo
                select new
                {
                    b.BatchNo,
                    b.TrxDtTime,
                    b.RefNo,
                    b.CustomsDocNo,
                    d.PoNo,
                    d.PoRelNo,
                    d.PoLineNo,
                    d.ICode,
                    d.ToStdQty,
                    d.DoNo,
                    d.InvNo,
                    d.Cost,
                    d.CostPrice
                })
                .ToListAsync(cancellationToken);

        var postedInvoices = poNos.Count == 0
            ? []
            : await (
                from d in db.PoInvoiceDetails.AsNoTracking()
                join h in db.PoInvoices.AsNoTracking()
                    on new { d.CompanyCode, d.BranchCode, d.DocNo }
                    equals new { h.CompanyCode, h.BranchCode, h.DocNo }
                where h.CompanyCode == companyCode
                    && h.BranchCode == branchCode
                    && h.Status == PoInvoiceStatuses.Posted
                    && h.Type == PoInvoiceTypes.Invoice
                    && !h.DeletedAtUtc.HasValue
                    && d.PoNo != null
                    && poNos.Contains(d.PoNo)
                orderby h.DocDate, h.DocNo, d.Line
                select new
                {
                    h.DocNo,
                    h.DocDate,
                    h.InvNo,
                    h.DoNo,
                    h.CustomsDocNo,
                    h.CurrRate,
                    d.PoNo,
                    d.PoRelNo,
                    d.PoLineNo,
                    d.StdQty,
                    d.NetAmount
                })
                .ToListAsync(cancellationToken);

        var scheduleCode = PoCjScheduleCodes.TryNormalize(cert.ScheduleCode, out var scNorm) ? scNorm : PoCjScheduleCodes.C1;
        var isOnBehalfC3 = string.Equals(scheduleCode, PoCjScheduleCodes.C3, StringComparison.OrdinalIgnoreCase);
        var scheduleNote = scheduleCode is PoCjScheduleCodes.C3 or PoCjScheduleCodes.C4 ? scheduleCode : string.Empty;

        var jadualRows = new List<PoCjJadualC01Row>();
        var classicRows = new List<PoCjClassicCj5Row>();
        var bil = 1;
        var classicIdx = 1;

        foreach (var certLine in certLines)
        {
            var code = certLine.ICode!.Trim();
            stockByCode.TryGetValue(code, out var stockInfo);
            var uom = certLine.ApprovedUom ?? stockInfo.StdUom ?? "UNIT";
            var hsCode = certLine.HsCode ?? stockInfo.HsCode;
            var desc = certLine.IDesc ?? code;
            var unitVal = latestUnitCostByItem.TryGetValue(code, out var lCost) && lCost > 0m
                ? lCost
                : stockInfo.UnitCost;

            var openQty = openingByItem.GetValueOrDefault(code);
            var closeQty = closingByItem.GetValueOrDefault(code);
            var mfgQty = mfgQtyByItem.GetValueOrDefault(code);
            var mfgVal = mfgValByItem.GetValueOrDefault(code);
            var scrapQty = scrapQtyByItem.GetValueOrDefault(code);
            var scrapVal = scrapValByItem.GetValueOrDefault(code);
            var otherQty = otherQtyByItem.GetValueOrDefault(code);
            var otherVal = otherValByItem.GetValueOrDefault(code);

            var itemPos = poDetails.Where(p => string.Equals(p.ICode?.Trim(), code, StringComparison.OrdinalIgnoreCase)).ToList();
            var runningRemaining = certLine.CjdOrderQty;

            var emittedForThisItem = false;

            foreach (var po in itemPos)
            {
                var consumedOnPo = PoCjRules.ComputeLineConsumedStdQty(po.Status, po.PoQty, po.RecvQty, po.ReturnQty, po.PackSz);
                runningRemaining = PoOrderCalc.RoundQty(runningRemaining - consumedOnPo);

                var supplierName = !string.IsNullOrWhiteSpace(po.VendName) ? po.VendName! : (po.VendCode ?? "-");
                var supplierSst = !string.IsNullOrWhiteSpace(po.VendCode) && suppSstByVendor.TryGetValue(po.VendCode.Trim(), out var gst)
                    ? gst
                    : null;

                var matchingGrs = grReceipts
                    .Where(g => string.Equals(g.PoNo, po.PoNo, StringComparison.OrdinalIgnoreCase)
                        && (!g.PoRelNo.HasValue || g.PoRelNo.Value <= 0 || g.PoRelNo.Value == po.PoRelNo)
                        && (!g.PoLineNo.HasValue || g.PoLineNo.Value == po.Line))
                    .ToList();

                var matchingInvs = postedInvoices
                    .Where(inv => string.Equals(inv.PoNo, po.PoNo, StringComparison.OrdinalIgnoreCase)
                        && (!inv.PoRelNo.HasValue || inv.PoRelNo.Value <= 0 || inv.PoRelNo.Value == po.PoRelNo)
                        && (!inv.PoLineNo.HasValue || inv.PoLineNo.Value == po.Line))
                    .ToList();

                var firstInv = matchingInvs.FirstOrDefault();
                var poStdUnitPrice = po.PoQty > 0m
                    ? decimal.Round(po.NetAmount / po.PoQty, 4, MidpointRounding.AwayFromZero)
                    : po.PoUnitPrice;

                if (matchingGrs.Count > 0)
                {
                    foreach (var gr in matchingGrs)
                    {
                        var grDate = gr.TrxDtTime.Date;
                        if (grDate < periodFrom || grDate > periodTo)
                        {
                            continue;
                        }

                        var qtyStd = PoOrderCalc.RoundQty(gr.ToStdQty ?? 0m);
                        var k1No = FirstNonEmpty(firstInv?.CustomsDocNo, gr.CustomsDocNo);
                        var invNo = FirstNonEmpty(firstInv?.InvNo, gr.InvNo);
                        var doNo = FirstNonEmpty(firstInv?.DoNo, gr.DoNo, gr.RefNo);
                        var refDisplay = FormatCustomsRefDisplay(grDate, invNo, doNo, k1No, po.PoNo);

                        decimal valRm = firstInv is not null && firstInv.StdQty > 0m
                            ? decimal.Round((firstInv.NetAmount * (firstInv.CurrRate > 0m ? firstInv.CurrRate : 1m)) * (qtyStd / firstInv.StdQty), 2, MidpointRounding.AwayFromZero)
                            : decimal.Round(gr.Cost ?? (qtyStd * (gr.CostPrice ?? poStdUnitPrice)), 2, MidpointRounding.AwayFromZero);

                        var carryItemSummary = !emittedForThisItem;
                        emittedForThisItem = true;

                        jadualRows.Add(new PoCjJadualC01Row
                        {
                            Bil = bil++,
                            ICode = code,
                            IDesc = desc,
                            HsCode = hsCode,
                            Uom = uom,
                            SupplierName = supplierName,
                            SupplierSstNo = supplierSst,
                            OpeningQty = carryItemSummary ? openQty : 0m,
                            OpeningValueRm = canViewCost ? (carryItemSummary ? decimal.Round(openQty * unitVal, 2, MidpointRounding.AwayFromZero) : 0m) : null,
                            PurchaseDate = grDate,
                            PoNo = po.PoNo,
                            InvNo = invNo,
                            DoNo = doNo,
                            CustomsK1No = k1No,
                            PurchaseRefDisplay = refDisplay,
                            PurchaseQty = qtyStd,
                            PurchaseValueRm = canViewCost ? valRm : null,
                            MfgTaxableQty = carryItemSummary ? mfgQty : 0m,
                            MfgTaxableValueRm = canViewCost ? (carryItemSummary ? mfgVal : 0m) : null,
                            MfgExemptQty = 0m,
                            MfgExemptValueRm = canViewCost ? 0m : null,
                            ScrapOrOtherQty = carryItemSummary ? PoOrderCalc.RoundQty(scrapQty + otherQty) : 0m,
                            ScrapOrOtherValueRm = canViewCost ? (carryItemSummary ? scrapVal + otherVal : 0m) : null,
                            OtherUsageNote = carryItemSummary && scrapQty > 0m ? $"Scrap: {scrapQty:n4}" : null,
                            ClosingQty = carryItemSummary ? closeQty : 0m,
                            ClosingValueRm = canViewCost ? (carryItemSummary ? decimal.Round(closeQty * unitVal, 2, MidpointRounding.AwayFromZero) : 0m) : null,
                            ScheduleNote = scheduleNote
                        });

                        classicRows.Add(new PoCjClassicCj5Row
                        {
                            RowNo = classicIdx++,
                            PurchaseDate = grDate,
                            ICode = code,
                            IDesc = desc,
                            HsCode = hsCode,
                            Uom = uom,
                            ApprovedQty = certLine.CjdOrderQty,
                            SupplierCj5 = isOnBehalfC3 ? null : supplierName,
                            SupplierCj5a = isOnBehalfC3 ? supplierName : null,
                            DocAndK1Ref = refDisplay,
                            QtyCj5 = isOnBehalfC3 ? 0m : qtyStd,
                            QtyCj5a = isOnBehalfC3 ? qtyStd : 0m,
                            UnitPriceRm = canViewCost ? (qtyStd > 0m ? decimal.Round(valRm / qtyStd, 4, MidpointRounding.AwayFromZero) : poStdUnitPrice) : null,
                            ValueRm = canViewCost ? valRm : null,
                            RemainingCj5Balance = runningRemaining,
                            MfgUsedQty = carryItemSummary ? mfgQty : 0m,
                            OtherUsedQty = carryItemSummary ? otherQty : 0m,
                            StockBalanceQty = carryItemSummary ? closeQty : 0m,
                            ScrapQty = carryItemSummary ? scrapQty : 0m,
                            PoNo = po.PoNo
                        });
                    }
                }
                else
                {
                    var poDt = (po.PoDate ?? periodFrom).Date;
                    if (poDt < periodFrom || poDt > periodTo)
                    {
                        continue;
                    }

                    var carryItemSummary = !emittedForThisItem;
                    emittedForThisItem = true;
                    var refDisplay = $"{poDt:dd/MM/yyyy} · PO {po.PoNo} (Pending GRN)";
                    var estValRm = decimal.Round(po.NetAmount, 2, MidpointRounding.AwayFromZero);

                    jadualRows.Add(new PoCjJadualC01Row
                    {
                        Bil = bil++,
                        ICode = code,
                        IDesc = desc,
                        HsCode = hsCode,
                        Uom = uom,
                        SupplierName = supplierName,
                        SupplierSstNo = supplierSst,
                        OpeningQty = carryItemSummary ? openQty : 0m,
                        OpeningValueRm = canViewCost ? (carryItemSummary ? decimal.Round(openQty * unitVal, 2, MidpointRounding.AwayFromZero) : 0m) : null,
                        PurchaseDate = poDt,
                        PoNo = po.PoNo,
                        PurchaseRefDisplay = refDisplay,
                        PurchaseQty = consumedOnPo,
                        PurchaseValueRm = canViewCost ? estValRm : null,
                        MfgTaxableQty = carryItemSummary ? mfgQty : 0m,
                        MfgTaxableValueRm = canViewCost ? (carryItemSummary ? mfgVal : 0m) : null,
                        MfgExemptQty = 0m,
                        MfgExemptValueRm = canViewCost ? 0m : null,
                        ScrapOrOtherQty = carryItemSummary ? PoOrderCalc.RoundQty(scrapQty + otherQty) : 0m,
                        ScrapOrOtherValueRm = canViewCost ? (carryItemSummary ? scrapVal + otherVal : 0m) : null,
                        OtherUsageNote = carryItemSummary && scrapQty > 0m ? $"Scrap: {scrapQty:n4}" : null,
                        ClosingQty = carryItemSummary ? closeQty : 0m,
                        ClosingValueRm = canViewCost ? (carryItemSummary ? decimal.Round(closeQty * unitVal, 2, MidpointRounding.AwayFromZero) : 0m) : null,
                        ScheduleNote = scheduleNote
                    });

                    classicRows.Add(new PoCjClassicCj5Row
                    {
                        RowNo = classicIdx++,
                        PurchaseDate = poDt,
                        ICode = code,
                        IDesc = desc,
                        HsCode = hsCode,
                        Uom = uom,
                        ApprovedQty = certLine.CjdOrderQty,
                        SupplierCj5 = isOnBehalfC3 ? null : supplierName,
                        SupplierCj5a = isOnBehalfC3 ? supplierName : null,
                        DocAndK1Ref = refDisplay,
                        QtyCj5 = isOnBehalfC3 ? 0m : consumedOnPo,
                        QtyCj5a = isOnBehalfC3 ? consumedOnPo : 0m,
                        UnitPriceRm = canViewCost ? poStdUnitPrice : null,
                        ValueRm = canViewCost ? estValRm : null,
                        RemainingCj5Balance = runningRemaining,
                        MfgUsedQty = carryItemSummary ? mfgQty : 0m,
                        OtherUsedQty = carryItemSummary ? otherQty : 0m,
                        StockBalanceQty = carryItemSummary ? closeQty : 0m,
                        ScrapQty = carryItemSummary ? scrapQty : 0m,
                        PoNo = po.PoNo
                    });
                }
            }

            // Even if there were zero purchases in this 3-month quarter, Jadual C-01 still reports Opening -> Mfg Usage -> Closing!
            if (!emittedForThisItem && (openQty > 0m || mfgQty > 0m || scrapQty > 0m || otherQty > 0m || closeQty > 0m))
            {
                jadualRows.Add(new PoCjJadualC01Row
                {
                    Bil = bil++,
                    ICode = code,
                    IDesc = desc,
                    HsCode = hsCode,
                    Uom = uom,
                    SupplierName = "-",
                    OpeningQty = openQty,
                    OpeningValueRm = canViewCost ? decimal.Round(openQty * unitVal, 2, MidpointRounding.AwayFromZero) : null,
                    PurchaseRefDisplay = "Tiada belian dalam tempoh",
                    PurchaseQty = 0m,
                    PurchaseValueRm = canViewCost ? 0m : null,
                    MfgTaxableQty = mfgQty,
                    MfgTaxableValueRm = canViewCost ? mfgVal : null,
                    MfgExemptQty = 0m,
                    MfgExemptValueRm = canViewCost ? 0m : null,
                    ScrapOrOtherQty = PoOrderCalc.RoundQty(scrapQty + otherQty),
                    ScrapOrOtherValueRm = canViewCost ? scrapVal + otherVal : null,
                    OtherUsageNote = scrapQty > 0m ? $"Scrap: {scrapQty:n4}" : null,
                    ClosingQty = closeQty,
                    ClosingValueRm = canViewCost ? decimal.Round(closeQty * unitVal, 2, MidpointRounding.AwayFromZero) : null,
                    ScheduleNote = scheduleNote
                });
            }
        }

        return PoCjOperationResult<PoCjStatementResult>.Ok(new PoCjStatementResult
        {
            CompanyName = companyName,
            CompanyRegNo = company?.RegistrationNo,
            CompanySstNo = company?.EInvSstNo ?? company?.TaxNo,
            CompanyAddress = companyAddress,
            CjNo = cert.CjNo,
            RelNo = cert.RelNo,
            ScheduleCode = scheduleCode,
            CjDtFrom = cert.CjDtFrom,
            CjDtTo = cert.CjDtTo,
            PeriodFrom = periodFrom,
            PeriodTo = periodTo,
            CanViewCost = canViewCost,
            PreparedBy = string.IsNullOrWhiteSpace(userId) ? "SYSTEM" : userId.Trim(),
            GeneratedAt = _dates.Now,
            JadualC01Rows = jadualRows,
            ClassicCj5Rows = classicRows
        });
    }

    private static async Task<List<PoCjQuotaLineRow>> LoadAllQuotaLinesAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        DateTime today,
        CancellationToken cancellationToken)
    {
        var rawLines = await (
            from d in db.PoCjDetails.AsNoTracking()
            join h in db.PoCjs.AsNoTracking()
                on new { d.CompanyCode, d.BranchCode, d.CjNo, d.RelNo }
                equals new { h.CompanyCode, h.BranchCode, h.CjNo, h.RelNo }
            where d.CompanyCode == companyCode && d.BranchCode == branchCode
            orderby h.CjDtTo ?? DateTime.MaxValue, h.CjNo, h.RelNo, d.Line
            select new
            {
                h.CjNo,
                h.RelNo,
                h.ScheduleCode,
                h.CjDtFrom,
                h.CjDtTo,
                h.IsActive,
                d.Line,
                d.ICode,
                d.IDesc,
                d.HsCode,
                d.ApprovedUom,
                d.CjdOrderQty
            })
            .ToListAsync(cancellationToken);

        var poLines = await db.PoOrderDetails.AsNoTracking()
            .Where(d => d.CompanyCode == companyCode
                && d.BranchCode == branchCode
                && d.CjNo != null
                && d.Order.Status != PoOrderStatuses.Cancelled)
            .Select(d => new
            {
                d.PoNo,
                d.PoRelNo,
                d.CjNo,
                d.CjRelNo,
                d.ICode,
                d.PoQty,
                d.RecvQty,
                d.ReturnQty,
                d.PackSz,
                d.Order.Status
            })
            .ToListAsync(cancellationToken);

        var committedByKey = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var receivedByKey = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var poCountByKey = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var p in poLines)
        {
            var code = (p.ICode ?? string.Empty).Trim();
            if (code.Length == 0 || string.IsNullOrWhiteSpace(p.CjNo))
            {
                continue;
            }

            var key = $"{PoCjRules.NormalizeCjNo(p.CjNo)}|{(p.CjRelNo is > 0 ? p.CjRelNo.Value : 1)}|{code}";
            var committed = PoCjRules.ComputeLineConsumedStdQty(p.Status, p.PoQty, p.RecvQty, p.ReturnQty, p.PackSz);
            var factor = p.PackSz > 0m ? p.PackSz : 1m;
            var netRecvStd = Math.Max(0m, PoOrderCalc.RoundQty((p.RecvQty - p.ReturnQty) * factor));

            committedByKey[key] = PoOrderCalc.RoundQty(committedByKey.GetValueOrDefault(key) + committed);
            receivedByKey[key] = PoOrderCalc.RoundQty(receivedByKey.GetValueOrDefault(key) + netRecvStd);

            if (!poCountByKey.TryGetValue(key, out var set))
            {
                set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                poCountByKey[key] = set;
            }

            set.Add($"{p.PoNo}|{p.PoRelNo}");
        }

        var list = new List<PoCjQuotaLineRow>(rawLines.Count);
        foreach (var r in rawLines)
        {
            var code = (r.ICode ?? string.Empty).Trim();
            var key = $"{PoCjRules.NormalizeCjNo(r.CjNo)}|{r.RelNo}|{code}";
            var committed = committedByKey.GetValueOrDefault(key);
            var received = receivedByKey.GetValueOrDefault(key);
            var remaining = PoOrderCalc.RoundQty(r.CjdOrderQty - committed);
            var state = PoCjRules.EvaluateExpiryState(r.IsActive, r.CjDtFrom, r.CjDtTo, r.CjdOrderQty, remaining, today);

            list.Add(new PoCjQuotaLineRow
            {
                CjNo = r.CjNo,
                RelNo = r.RelNo,
                ScheduleCode = PoCjScheduleCodes.TryNormalize(r.ScheduleCode, out var sc) ? sc : PoCjScheduleCodes.C1,
                CjDtFrom = r.CjDtFrom,
                CjDtTo = r.CjDtTo,
                IsActive = r.IsActive,
                ExpiryState = state,
                Line = r.Line,
                ICode = code,
                IDesc = r.IDesc,
                HsCode = r.HsCode,
                ApprovedUom = r.ApprovedUom,
                ApprovedStdQty = r.CjdOrderQty,
                PoCommittedStdQty = committed,
                GrnReceivedStdQty = received,
                RemainingStdQty = remaining,
                UsagePct = PoCjRules.ComputeUsagePercent(r.CjdOrderQty, committed),
                LinkedPoCount = poCountByKey.TryGetValue(key, out var poSet) ? poSet.Count : 0
            });
        }

        return list;
    }

    private static List<PoCjQuotaLineRow> ApplyQuotaFilter(
        IReadOnlyList<PoCjQuotaLineRow> source,
        PoCjQuotaFilter filter)
    {
        IEnumerable<PoCjQuotaLineRow> query = source;

        if (!string.IsNullOrWhiteSpace(filter.CjNo))
        {
            var no = PoCjRules.NormalizeCjNo(filter.CjNo);
            query = query.Where(x => string.Equals(x.CjNo, no, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(filter.ScheduleCode))
        {
            var sc = filter.ScheduleCode.Trim().ToUpperInvariant();
            query = query.Where(x => string.Equals(x.ScheduleCode, sc, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(filter.StatusFilter) && !string.Equals(filter.StatusFilter, "ALL", StringComparison.OrdinalIgnoreCase))
        {
            var sf = filter.StatusFilter.Trim().ToUpperInvariant();
            query = sf switch
            {
                "ACTIVE" => query.Where(x => x.IsActive && x.ExpiryState != PoCjExpiryStates.Expired),
                "EXPIRING" => query.Where(x => x.ExpiryState == PoCjExpiryStates.Expiring),
                "LOW_QUOTA" => query.Where(x => x.IsActive && x.ExpiryState is PoCjExpiryStates.LowQuota or PoCjExpiryStates.Depleted),
                "EXPIRED" => query.Where(x => x.ExpiryState == PoCjExpiryStates.Expired),
                "INACTIVE" => query.Where(x => !x.IsActive),
                "OVER_RECEIVED" => query.Where(x => x.OverReceivedWarning),
                _ => query.Where(x => string.Equals(x.ExpiryState, sf, StringComparison.OrdinalIgnoreCase))
            };
        }

        if (!string.IsNullOrWhiteSpace(filter.SearchText))
        {
            var term = filter.SearchText.Trim();
            query = query.Where(x =>
                x.CjNo.Contains(term, StringComparison.OrdinalIgnoreCase)
                || x.ICode.Contains(term, StringComparison.OrdinalIgnoreCase)
                || (x.IDesc != null && x.IDesc.Contains(term, StringComparison.OrdinalIgnoreCase))
                || (x.HsCode != null && x.HsCode.Contains(term, StringComparison.OrdinalIgnoreCase)));
        }

        return query.ToList();
    }

    private static string FormatCustomsRefDisplay(
        DateTime date,
        string? invNo,
        string? doNo,
        string? k1No,
        string? poNo)
    {
        var parts = new List<string> { date.ToString("dd/MM/yyyy") };
        if (!string.IsNullOrWhiteSpace(k1No))
        {
            parts.Add($"K1: {k1No.Trim()}");
        }

        if (!string.IsNullOrWhiteSpace(invNo))
        {
            parts.Add($"INV: {invNo.Trim()}");
        }

        if (!string.IsNullOrWhiteSpace(doNo))
        {
            parts.Add($"DO: {doNo.Trim()}");
        }

        if (parts.Count == 1 && !string.IsNullOrWhiteSpace(poNo))
        {
            parts.Add($"PO: {poNo.Trim()}");
        }

        return string.Join(" / ", parts);
    }

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x))?.Trim();

    private static async Task<string> ResolveCompanyDisplayNameAsync(
        AppDbContext db,
        string companyCode,
        CancellationToken cancellationToken)
    {
        var comp = await db.Companies.AsNoTracking()
            .Where(x => x.CompanyCode == companyCode)
            .Select(x => new { x.LegalName, x.CompanyName })
            .FirstOrDefaultAsync(cancellationToken);
        return !string.IsNullOrWhiteSpace(comp?.LegalName)
            ? comp.LegalName.Trim()
            : !string.IsNullOrWhiteSpace(comp?.CompanyName)
                ? comp.CompanyName.Trim()
                : companyCode;
    }

    private static string FormatCompanyAddress(Model.Entities.Company? company)
    {
        if (company is null)
        {
            return "-";
        }

        var parts = new[]
        {
            company.Address1,
            company.Address2,
            company.Address3,
            string.Join(" ", new[] { company.PostCode, company.City }.Where(s => !string.IsNullOrWhiteSpace(s))),
            company.State,
            company.Country
        }
        .Where(s => !string.IsNullOrWhiteSpace(s))
        .Select(s => s!.Trim())
        .ToList();

        return parts.Count == 0 ? "-" : string.Join(", ", parts);
    }

    private async Task<bool> CanAccessReportAsync(CancellationToken cancellationToken) =>
        await _accessRights.CanAsync(MenuCodes.PurchaseCjReport, PermissionCodes.Access, cancellationToken)
        || await _accessRights.CanAsync(MenuCodes.PurchaseCj, PermissionCodes.Access, cancellationToken);

    private async Task<bool> CanExportReportAsync(CancellationToken cancellationToken) =>
        await _accessRights.CanAsync(MenuCodes.PurchaseCjReport, PermissionCodes.Export, cancellationToken)
        || await _accessRights.CanAsync(MenuCodes.PurchaseCjReport, PermissionCodes.Access, cancellationToken);

    private async Task<bool> CanViewCostAsync(CancellationToken cancellationToken) =>
        await _accessRights.CanAsync(MenuCodes.PurchaseCjReport, PermissionCodes.ViewCost, cancellationToken)
        || await _accessRights.CanAsync(MenuCodes.PurchaseOrder, PermissionCodes.ViewCost, cancellationToken);
}
