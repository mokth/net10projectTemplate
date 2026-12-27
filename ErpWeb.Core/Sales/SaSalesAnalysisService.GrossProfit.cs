using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Model.Data;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Sales;

public sealed partial class SaSalesAnalysisService
{
    public const int MaxGrossProfitLines = 50_000;
    private const int GrossProfitChunkSize = 5_000;
    private const decimal GpEpsilon = 0.0000005m;

    public async Task<IvMasterOperationResult<SaGrossProfitAnalysisResult>> GetGrossProfitAnalysisAsync(
        SaGrossProfitAnalysisQuery query,
        CancellationToken cancellationToken = default)
    {
        var scope = _tenant.TryBranchScope();
        if (scope is null || string.IsNullOrWhiteSpace(scope.BranchCode))
        {
            return IvMasterOperationResult<SaGrossProfitAnalysisResult>.Fail(
                IvMasterErrorCode.InvalidScope,
                "Invalid company or branch context.");
        }

        var canAccess = await _accessRights.CanAsync(MenuCodes.SalesGrossProfit, PermissionCodes.Access, cancellationToken);
        if (!canAccess)
        {
            return IvMasterOperationResult<SaGrossProfitAnalysisResult>.Fail(
                IvMasterErrorCode.AccessDenied,
                "Not authorized.");
        }

        var canViewProfit = await _accessRights.CanAsync(MenuCodes.SalesGrossProfit, PermissionCodes.ViewProfit, cancellationToken);
        var canViewCost = canViewProfit || await _accessRights.CanAsync(MenuCodes.SalesGrossProfit, PermissionCodes.ViewCost, cancellationToken);
        if (!canViewProfit && !canViewCost)
        {
            return IvMasterOperationResult<SaGrossProfitAnalysisResult>.Fail(
                IvMasterErrorCode.AccessDenied,
                "Gross Profit analysis requires VIEW_PROFIT or VIEW_COST permission.");
        }

        if (query?.DateFrom is null || query.DateTo is null)
        {
            return IvMasterOperationResult<SaGrossProfitAnalysisResult>.Fail(
                IvMasterErrorCode.Validation,
                "A from date and a to date are required.");
        }

        var from = query.DateFrom.Value.Date;
        var toInclusive = query.DateTo.Value.Date;
        if (toInclusive < from)
        {
            return IvMasterOperationResult<SaGrossProfitAnalysisResult>.Fail(
                IvMasterErrorCode.Validation,
                "The to date cannot be before the from date.");
        }

        var threshold = query.LowMarginThresholdPercent ?? SaGrossProfitAnalysisQuery.DefaultLowMarginThresholdPercent;

        // Delegate 100% of COGS, return allocation chain collapsing, and linked CN/DN revenue netting
        // to the authoritative SalesGrossProfitInquiryService without modifying any costing rules.
        var baseRows = new List<SalesGrossProfitInquiryRow>();
        var skip = 0;
        while (true)
        {
            var page = await _grossProfitInquiry.SearchAsync(
                new SalesGrossProfitInquiryQuery
                {
                    DateFrom = from,
                    DateTo = toInclusive,
                    InvoiceNo = query.InvoiceNo,
                    CustomerCode = query.CustCode,
                    ItemCode = query.ItemCode,
                    IncludeUnresolvedRows = true,
                    Skip = skip,
                    Take = GrossProfitChunkSize
                },
                cancellationToken);

            if (page.TotalCount > MaxGrossProfitLines)
            {
                return IvMasterOperationResult<SaGrossProfitAnalysisResult>.Fail(
                    IvMasterErrorCode.Validation,
                    $"The selected scope exceeds {MaxGrossProfitLines:N0} posted invoice lines. Narrow the date range or add filters.");
            }

            if (page.Rows.Count == 0)
            {
                break;
            }

            baseRows.AddRange(page.Rows);
            skip += page.Rows.Count;
            if (skip >= page.TotalCount)
            {
                break;
            }
        }

        if (baseRows.Count == 0)
        {
            return IvMasterOperationResult<SaGrossProfitAnalysisResult>.Ok(new SaGrossProfitAnalysisResult());
        }

        var company = scope.CompanyCode;
        var branch = scope.BranchCode!;

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var invoiceNos = baseRows
            .Select(x => x.Invoice)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var itemCodes = baseRows
            .Select(x => x.Item)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var invHeaders = await db.SaInvoices.AsNoTracking()
            .Where(x => x.CompanyCode == company && x.BranchCode == branch && invoiceNos.Contains(x.InvNo))
            .Select(x => new { x.InvNo, x.SalesmanCode, x.ProjId })
            .ToListAsync(cancellationToken);
        var headerByInv = invHeaders.ToDictionary(x => x.InvNo, StringComparer.OrdinalIgnoreCase);

        var invDetails = await db.SaInvoiceDetails.AsNoTracking()
            .Where(x => x.CompanyCode == company && x.BranchCode == branch && invoiceNos.Contains(x.InvNo))
            .Select(x => new
            {
                x.InvNo,
                x.Line,
                x.IDesc,
                x.StdUom,
                x.UnitPrice,
                x.PricingSource,
                x.OriginalUnitPrice,
                x.OverrideReason
            })
            .ToListAsync(cancellationToken);
        var detailByKey = invDetails.ToDictionary(x => (x.InvNo.ToUpperInvariant(), x.Line));

        var itemMasters = await db.IvStockMasters.AsNoTracking()
            .Where(x => x.CompanyCode == company && itemCodes.Contains(x.ICode))
            .Select(x => new { x.ICode, x.IDesc, x.IClassCode, x.StdUom })
            .ToListAsync(cancellationToken);
        var masterByItem = itemMasters.ToDictionary(x => x.ICode, StringComparer.OrdinalIgnoreCase);

        var salesmanFilter = CleanFilter(query.SalesmanCode);
        var projFilter = CleanFilter(query.ProjId);
        var classFilter = CleanFilter(query.ClassCode);

        var enriched = new List<SaGrossProfitLineRow>(baseRows.Count);
        foreach (var row in baseRows)
        {
            headerByInv.TryGetValue(row.Invoice, out var hdr);
            detailByKey.TryGetValue((row.Invoice.ToUpperInvariant(), row.InvoiceLine), out var dtl);
            masterByItem.TryGetValue(row.Item, out var mst);

            var salesman = CleanFilter(hdr?.SalesmanCode);
            var projId = CleanFilter(hdr?.ProjId);
            var classCode = CleanFilter(mst?.IClassCode);
            var isOverride = dtl is not null && SaPriceOverridePolicy.IsOverride(dtl.UnitPrice, dtl.OriginalUnitPrice);

            if (salesmanFilter is not null && !string.Equals(salesman, salesmanFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (projFilter is not null && !string.Equals(projId, projFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (classFilter is not null && !string.Equals(classCode, classFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (query.OverridesOnly && !isOverride)
            {
                continue;
            }

            var resolved = row.CogsResolved && row.RevenueResolved;
            var isBelowCost = resolved && row.GrossProfit is decimal gp && gp < -GpEpsilon;
            var isLowMargin = resolved && !isBelowCost && row.GrossMarginPercent is decimal gm && gm < threshold;

            var include = query.ExceptionMode switch
            {
                SaGrossProfitExceptionMode.BelowCostOnly => isBelowCost,
                SaGrossProfitExceptionMode.LowMarginOnly => isBelowCost || isLowMargin,
                SaGrossProfitExceptionMode.UnresolvedOnly => !resolved,
                _ => true
            };

            if (!include)
            {
                continue;
            }

            var status = !row.CogsResolved
                ? "Unresolved COGS"
                : !row.RevenueResolved
                    ? "Unresolved CN/DN"
                    : isBelowCost
                        ? "Below Cost"
                        : isLowMargin
                            ? "Low Margin"
                            : "Healthy";

            var stdUom = CleanFilter(dtl?.StdUom) ?? CleanFilter(mst?.StdUom);
            var itemDesc = CleanFilter(mst?.IDesc) ?? CleanFilter(dtl?.IDesc);

            enriched.Add(new SaGrossProfitLineRow
            {
                Invoice = row.Invoice,
                Date = row.Date,
                InvoiceLine = row.InvoiceLine,
                Customer = row.Customer,
                CustomerName = row.CustomerName,
                SalesmanCode = salesman,
                ProjId = projId,
                Item = row.Item,
                ItemDescription = itemDesc,
                ClassCode = classCode,
                StdUom = stdUom,
                Qty = row.Qty,
                NetSales = Money(row.NetSales),
                UnitNetSales = row.Qty > GpEpsilon ? Math.Round(row.NetSales / row.Qty, 4, MidpointRounding.AwayFromZero) : null,
                Cogs = row.Cogs is decimal c ? Money(c) : null,
                UnitCogs = row.Cogs is decimal uc && row.Qty > GpEpsilon ? Math.Round(uc / row.Qty, 4, MidpointRounding.AwayFromZero) : null,
                GrossProfit = row.GrossProfit is decimal g ? Money(g) : null,
                GrossMarginPercent = row.GrossMarginPercent is decimal m ? Math.Round(m, 2, MidpointRounding.AwayFromZero) : null,
                PricingSource = dtl?.PricingSource,
                HasPriceOverride = isOverride,
                OverrideReason = dtl?.OverrideReason,
                CogsOwnerType = row.CogsOwnerType,
                CogsOwnerNo = row.CogsOwnerNo,
                CogsResolved = row.CogsResolved,
                RevenueResolved = row.RevenueResolved,
                MarginStatus = status
            });
        }

        if (enriched.Count == 0)
        {
            return IvMasterOperationResult<SaGrossProfitAnalysisResult>.Ok(new SaGrossProfitAnalysisResult());
        }

        var classCodes = enriched
            .Where(x => !string.IsNullOrWhiteSpace(x.ClassCode))
            .Select(x => x.ClassCode!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var classNames = classCodes.Count == 0
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : (await db.IvClasses.AsNoTracking()
                .Where(x => x.CompanyCode == company && classCodes.Contains(x.IClassCode))
                .Select(x => new { x.IClassCode, x.IDesc })
                .ToListAsync(cancellationToken))
            .Where(x => !string.IsNullOrWhiteSpace(x.IDesc))
            .ToDictionary(x => x.IClassCode, x => x.IDesc!.Trim(), StringComparer.OrdinalIgnoreCase);

        var repCodes = enriched
            .Where(x => !string.IsNullOrWhiteSpace(x.SalesmanCode))
            .Select(x => x.SalesmanCode!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var repNames = repCodes.Count == 0
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : (await db.SaSalesReps.AsNoTracking()
                .Where(x => x.CompanyCode == company && repCodes.Contains(x.SrepCode))
                .Select(x => new { SalesRepCode = x.SrepCode, Name = x.SrepName })
                .ToListAsync(cancellationToken))
            .Where(x => !string.IsNullOrWhiteSpace(x.Name))
            .ToDictionary(x => x.SalesRepCode, x => x.Name!.Trim(), StringComparer.OrdinalIgnoreCase);

        var resolvedLines = enriched.Where(x => x.IsFullyResolved).ToList();
        var totalNetSales = Money(resolvedLines.Sum(x => x.NetSales));
        var totalCogs = Money(resolvedLines.Sum(x => x.Cogs ?? 0m));
        var totalGp = Money(totalNetSales - totalCogs);
        var belowCostCount = resolvedLines.Count(x => (x.GrossProfit ?? 0m) < -GpEpsilon);
        var lowMarginCount = resolvedLines.Count(x => (x.GrossProfit ?? 0m) >= -GpEpsilon && x.GrossMarginPercent is decimal gm && gm < threshold);

        var totals = new SaGrossProfitAnalysisTotals
        {
            ResolvedLineCount = resolvedLines.Count,
            UnresolvedLineCount = enriched.Count - resolvedLines.Count,
            BelowCostLineCount = belowCostCount,
            LowMarginLineCount = lowMarginCount,
            Qty = Math.Round(resolvedLines.Sum(x => x.Qty), 4, MidpointRounding.AwayFromZero),
            NetSales = totalNetSales,
            Cogs = totalCogs,
            GrossProfit = totalGp,
            GrossMarginPercent = Math.Abs(totalNetSales) <= GpEpsilon
                ? null
                : Math.Round(totalGp / totalNetSales * 100m, 2, MidpointRounding.AwayFromZero)
        };

        var byItem = BuildGpRollup(
            enriched,
            x => x.Item,
            (key, grp) => grp.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.ItemDescription))?.ItemDescription,
            includeUom: true);

        var byCategory = BuildGpRollup(
            enriched,
            x => x.ClassCode ?? "(unknown)",
            (key, _) => key != "(unknown)" && classNames.TryGetValue(key, out var desc) ? desc : null,
            includeUom: false);

        var byCustomer = BuildGpRollup(
            enriched,
            x => string.IsNullOrWhiteSpace(x.Customer) ? BlankLabel : x.Customer,
            (_, grp) => grp.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.CustomerName))?.CustomerName,
            includeUom: false);

        var bySalesman = BuildGpRollup(
            enriched,
            x => string.IsNullOrWhiteSpace(x.SalesmanCode) ? BlankLabel : x.SalesmanCode!,
            (key, _) => key != BlankLabel && repNames.TryGetValue(key, out var name) ? name : null,
            includeUom: false);

        var byProject = BuildGpRollup(
            enriched,
            x => string.IsNullOrWhiteSpace(x.ProjId) ? BlankLabel : x.ProjId!,
            (_, _) => null,
            includeUom: false);

        return IvMasterOperationResult<SaGrossProfitAnalysisResult>.Ok(new SaGrossProfitAnalysisResult
        {
            Totals = totals,
            Lines = enriched,
            ByItem = byItem,
            ByCategory = byCategory,
            ByCustomer = byCustomer,
            BySalesman = bySalesman,
            ByProject = byProject
        });
    }

    private static List<SaGrossProfitRollupRow> BuildGpRollup(
        List<SaGrossProfitLineRow> lines,
        Func<SaGrossProfitLineRow, string> keySelector,
        Func<string, IEnumerable<SaGrossProfitLineRow>, string?> descResolver,
        bool includeUom)
    {
        return lines
            .GroupBy(
                x => (Key: keySelector(x), Uom: includeUom ? (x.StdUom ?? string.Empty) : string.Empty),
                new GpKeyComparer())
            .Select(g =>
            {
                var first = g.First();
                var key = keySelector(first);
                var resolved = g.Where(x => x.IsFullyResolved).ToList();
                var net = Money(resolved.Sum(x => x.NetSales));
                var cogs = Money(resolved.Sum(x => x.Cogs ?? 0m));
                var gp = Money(net - cogs);

                return new SaGrossProfitRollupRow
                {
                    Key = key,
                    Description = descResolver(key, g),
                    Uom = includeUom && !string.IsNullOrWhiteSpace(first.StdUom) ? first.StdUom : null,
                    ResolvedLineCount = resolved.Count,
                    UnresolvedLineCount = g.Count() - resolved.Count,
                    BelowCostLineCount = resolved.Count(x => (x.GrossProfit ?? 0m) < -GpEpsilon),
                    Qty = Math.Round(resolved.Sum(x => x.Qty), 4, MidpointRounding.AwayFromZero),
                    NetSales = net,
                    Cogs = cogs,
                    GrossProfit = gp,
                    GrossMarginPercent = Math.Abs(net) <= GpEpsilon
                        ? null
                        : Math.Round(gp / net * 100m, 2, MidpointRounding.AwayFromZero)
                };
            })
            .OrderByDescending(x => x.GrossProfit)
            .ThenBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string? CleanFilter(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private sealed class GpKeyComparer : IEqualityComparer<(string Key, string Uom)>
    {
        public bool Equals((string Key, string Uom) x, (string Key, string Uom) y) =>
            string.Equals(x.Key, y.Key, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Uom, y.Uom, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Key, string Uom) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Key),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Uom));
    }
}
