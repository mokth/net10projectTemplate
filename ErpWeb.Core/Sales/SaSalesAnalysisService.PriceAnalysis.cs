using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Model.Data;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Sales;

public sealed partial class SaSalesAnalysisService
{
    public const int MaxPriceAnalysisLines = 100_000;
    private const decimal PriceEpsilon = 0.0001m;

    public async Task<IvMasterOperationResult<SaPriceAnalysisResult>> GetPriceAnalysisAsync(
        SaPriceAnalysisQuery query,
        CancellationToken cancellationToken = default)
    {
        var gate = await GateAsync(MenuCodes.SalesPriceAnalysis, cancellationToken);
        if (gate.Error is not null)
        {
            return IvMasterOperationResult<SaPriceAnalysisResult>.Fail(gate.Error.Value, gate.Message!);
        }

        if (query?.DateFrom is null || query.DateTo is null)
        {
            return IvMasterOperationResult<SaPriceAnalysisResult>.Fail(
                IvMasterErrorCode.Validation,
                "A from date and a to date are required.");
        }

        var from = query.DateFrom.Value.Date;
        var toInclusive = query.DateTo.Value.Date;
        if (toInclusive < from)
        {
            return IvMasterOperationResult<SaPriceAnalysisResult>.Fail(
                IvMasterErrorCode.Validation,
                "The to date cannot be before the from date.");
        }

        var toExclusive = toInclusive.AddDays(1);
        var company = gate.CompanyCode!;

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var invoices = db.SaInvoices.AsNoTracking()
            .Where(x => x.CompanyCode == company
                        && x.DeletedAtUtc == null
                        && x.Status == SaInvoiceStatuses.Posted
                        && x.InvDate >= from
                        && x.InvDate < toExclusive);

        if (!string.IsNullOrWhiteSpace(query.BranchCode))
        {
            var branch = query.BranchCode.Trim();
            invoices = invoices.Where(x => x.BranchCode == branch);
        }

        if (!string.IsNullOrWhiteSpace(query.CustCode))
        {
            var cust = query.CustCode.Trim();
            invoices = invoices.Where(x => x.CustCode == cust);
        }

        if (!string.IsNullOrWhiteSpace(query.CustGroupCode))
        {
            var group = query.CustGroupCode.Trim();
            invoices = invoices.Where(x => x.CustGroupCode == group);
        }

        if (!string.IsNullOrWhiteSpace(query.SalesmanCode))
        {
            var rep = query.SalesmanCode.Trim();
            invoices = invoices.Where(x => x.SalesmanCode == rep);
        }

        var joined =
            from i in invoices
            join d in db.SaInvoiceDetails.AsNoTracking()
                on new { i.CompanyCode, i.BranchCode, i.InvNo } equals new { d.CompanyCode, d.BranchCode, d.InvNo }
            join sm in db.IvStockMasters.AsNoTracking()
                on new { d.CompanyCode, d.ICode } equals new { sm.CompanyCode, sm.ICode } into smj
            from sm in smj.DefaultIfEmpty()
            where d.ICode != null && d.ICode != "" && (d.StdQty > 0m || d.Qty > 0m)
            select new
            {
                i.CustCode,
                i.CustName,
                i.SalesmanCode,
                i.CurrRate,
                d.ICode,
                d.IDesc,
                d.Qty,
                d.StdQty,
                d.StdUom,
                d.UnitPrice,
                d.Amount,
                d.NetAmount,
                d.LocalAmount,
                d.TaxAmt,
                d.IsInclusive,
                d.PricingSource,
                d.OriginalUnitPrice,
                d.OverrideReason,
                MasterDesc = sm != null ? sm.IDesc : null,
                ClassCode = sm != null ? sm.IClassCode : null,
                Brand = sm != null ? sm.Brand : null,
                MasterStdUom = sm != null ? sm.StdUom : null,
                MasterSellingUom = sm != null ? sm.SellingUom : null,
                MasterStdPackSize = sm != null ? sm.StdPackSize : null,
                MasterSellingPrice = sm != null ? sm.SellingPrice : null
            };

        if (!string.IsNullOrWhiteSpace(query.ItemCode))
        {
            var item = query.ItemCode.Trim();
            joined = joined.Where(x => x.ICode == item);
        }

        if (!string.IsNullOrWhiteSpace(query.ClassCode))
        {
            var cls = query.ClassCode.Trim();
            joined = joined.Where(x => x.ClassCode == cls);
        }

        if (!string.IsNullOrWhiteSpace(query.Brand))
        {
            var brand = query.Brand.Trim();
            joined = joined.Where(x => x.Brand == brand);
        }

        if (query.OverridesOnly)
        {
            joined = joined.Where(x => x.OriginalUnitPrice != null && x.OriginalUnitPrice != x.UnitPrice);
        }

        var rawLines = await joined
            .Take(MaxPriceAnalysisLines + 1)
            .ToListAsync(cancellationToken);

        if (rawLines.Count > MaxPriceAnalysisLines)
        {
            return IvMasterOperationResult<SaPriceAnalysisResult>.Fail(
                IvMasterErrorCode.Validation,
                $"The selected scope exceeds {MaxPriceAnalysisLines:N0} posted invoice lines. Narrow the date range or filter by item, category, customer, or salesperson.");
        }

        var sourceFilter = string.IsNullOrWhiteSpace(query.PricingSource) ? null : query.PricingSource.Trim();

        var prepared = new List<PreparedPriceLine>(rawLines.Count);
        foreach (var row in rawLines)
        {
            var isOverride = SaPriceOverridePolicy.IsOverride(row.UnitPrice, row.OriginalUnitPrice);
            var effectiveSourceKey = ClassifyEffectiveSourceKey(row.PricingSource, isOverride);
            if (sourceFilter is not null && !string.Equals(effectiveSourceKey, sourceFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var rate = row.CurrRate > 0m ? row.CurrRate : 1m;
            var stdQty = row.StdQty > 0m ? row.StdQty : row.Qty;
            var grossBase = row.Amount * rate;
            var netBase = Math.Abs(row.LocalAmount) > PriceEpsilon || Math.Abs(row.NetAmount) <= PriceEpsilon
                ? row.LocalAmount
                : row.NetAmount * rate;
            var discountBase = Math.Max(0m, grossBase - netBase);
            var isFoc = stdQty > 0m && Math.Abs(netBase) <= PriceEpsilon;

            decimal downwardOverrideBase = 0m;
            decimal upwardOverrideBase = 0m;
            if (isOverride && row.OriginalUnitPrice is decimal orig)
            {
                var exFactor = ResolveExclusiveBasisFactor(row.IsInclusive, row.Qty, row.UnitPrice, row.Amount, row.NetAmount, row.TaxAmt);
                var deltaBase = (orig - row.UnitPrice) * exFactor * row.Qty * rate;
                if (deltaBase > 0m)
                {
                    downwardOverrideBase = deltaBase;
                }
                else if (deltaBase < 0m)
                {
                    upwardOverrideBase = -deltaBase;
                }
            }

            var stdUom = !string.IsNullOrWhiteSpace(row.StdUom)
                ? row.StdUom.Trim()
                : !string.IsNullOrWhiteSpace(row.MasterStdUom)
                    ? row.MasterStdUom.Trim()
                    : null;

            prepared.Add(new PreparedPriceLine
            {
                ICode = row.ICode!.Trim(),
                IDesc = !string.IsNullOrWhiteSpace(row.MasterDesc) ? row.MasterDesc.Trim() : row.IDesc?.Trim(),
                ClassCode = row.ClassCode?.Trim(),
                Brand = row.Brand?.Trim(),
                StdUom = stdUom,
                MasterSellingPrice = row.MasterSellingPrice,
                MasterSellingUom = row.MasterSellingUom?.Trim(),
                MasterStdUom = row.MasterStdUom?.Trim(),
                MasterStdPackSize = row.MasterStdPackSize,
                CustCode = string.IsNullOrWhiteSpace(row.CustCode) ? BlankLabel : row.CustCode.Trim(),
                CustName = row.CustName?.Trim(),
                SalesmanCode = string.IsNullOrWhiteSpace(row.SalesmanCode) ? BlankLabel : row.SalesmanCode.Trim(),
                StdQty = stdQty,
                GrossBase = grossBase,
                NetBase = netBase,
                DiscountBase = discountBase,
                IsFoc = isFoc,
                IsOverride = isOverride,
                DownwardOverrideBase = downwardOverrideBase,
                UpwardOverrideBase = upwardOverrideBase,
                OverrideReason = string.IsNullOrWhiteSpace(row.OverrideReason) ? null : row.OverrideReason.Trim(),
                EffectiveSourceKey = effectiveSourceKey
            });
        }

        if (prepared.Count == 0)
        {
            return IvMasterOperationResult<SaPriceAnalysisResult>.Ok(new SaPriceAnalysisResult());
        }

        var repCodes = prepared
            .Select(x => x.SalesmanCode)
            .Where(x => x != BlankLabel)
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

        var totalLines = prepared.Count;
        var overriddenCount = prepared.Count(x => x.IsOverride);
        var focCount = prepared.Count(x => x.IsFoc);
        var totalGrossBase = Money(prepared.Sum(x => x.GrossBase));
        var totalNetBase = Money(prepared.Sum(x => x.NetBase));
        var totalDiscountBase = Money(prepared.Sum(x => x.DiscountBase));
        var totalDownwardOverride = Money(prepared.Sum(x => x.DownwardOverrideBase));
        var totalUpwardOverride = Money(prepared.Sum(x => x.UpwardOverrideBase));

        var totals = new SaPriceAnalysisTotals
        {
            TotalLines = totalLines,
            OverriddenLineCount = overriddenCount,
            OverrideRatePercent = RoundPct(overriddenCount, totalLines),
            FocLineCount = focCount,
            GrossBaseAmount = totalGrossBase,
            NetBilledBaseAmount = totalNetBase,
            DiscountGiveawayBaseAmount = totalDiscountBase,
            DownwardOverrideGiveawayBaseAmount = totalDownwardOverride,
            UpwardOverrideGainBaseAmount = totalUpwardOverride
        };

        var items = prepared
            .GroupBy(x => (Key: x.ICode.ToUpperInvariant(), Uom: (x.StdUom ?? string.Empty).ToUpperInvariant()))
            .Select(g =>
            {
                var first = g.First();
                var paidLines = g.Where(x => !x.IsFoc && x.StdQty > 0m).ToList();
                var paidQty = paidLines.Sum(x => x.StdQty);
                var focQty = g.Where(x => x.IsFoc).Sum(x => x.StdQty);
                var allQty = paidQty + focQty;
                var netAmount = Money(g.Sum(x => x.NetBase));
                var paidNetAmount = paidLines.Sum(x => x.NetBase);

                decimal? minUnit = paidLines.Count > 0
                    ? Math.Round(paidLines.Min(x => x.NetBase / x.StdQty), 4, MidpointRounding.AwayFromZero)
                    : null;
                decimal? maxUnit = paidLines.Count > 0
                    ? Math.Round(paidLines.Max(x => x.NetBase / x.StdQty), 4, MidpointRounding.AwayFromZero)
                    : null;
                decimal? paidAsp = paidQty > 0m
                    ? Math.Round(paidNetAmount / paidQty, 4, MidpointRounding.AwayFromZero)
                    : null;
                decimal? effAsp = allQty > 0m
                    ? Math.Round(g.Sum(x => x.NetBase) / allQty, 4, MidpointRounding.AwayFromZero)
                    : null;

                var defaultPerStd = ResolveDefaultPricePerStdUom(
                    first.MasterSellingPrice,
                    first.MasterSellingUom,
                    first.MasterStdUom ?? first.StdUom,
                    first.MasterStdPackSize);

                decimal? spreadPct = minUnit is decimal min && maxUnit is decimal max && paidAsp is decimal asp && asp > 0m
                    ? Math.Round((max - min) / asp * 100m, 2, MidpointRounding.AwayFromZero)
                    : null;

                decimal? realizationPct = defaultPerStd is decimal def && def > 0m && paidAsp is decimal pAsp
                    ? Math.Round(pAsp / def * 100m, 2, MidpointRounding.AwayFromZero)
                    : null;

                var lineCount = g.Count();
                var ovrCount = g.Count(x => x.IsOverride);

                return new SaItemPriceRealizationRow
                {
                    ICode = first.ICode,
                    IDesc = first.IDesc,
                    ClassCode = first.ClassCode,
                    Brand = first.Brand,
                    StdUom = first.StdUom,
                    CurrentDefaultPricePerStdUom = defaultPerStd,
                    RawDefaultPrice = first.MasterSellingPrice,
                    RawDefaultUom = first.MasterSellingUom ?? first.MasterStdUom ?? first.StdUom,
                    InvoiceLineCount = lineCount,
                    CustomerCount = g.Select(x => x.CustCode).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                    PaidStdQty = paidQty,
                    FocStdQty = focQty,
                    NetBilledBaseAmount = netAmount,
                    MinPaidBaseUnitPrice = minUnit,
                    PaidAspBase = paidAsp,
                    EffectiveAspBase = effAsp,
                    MaxPaidBaseUnitPrice = maxUnit,
                    PriceSpreadPercent = spreadPct,
                    RealizationVsDefaultPercent = realizationPct,
                    OverrideLinePercent = RoundPct(ovrCount, lineCount)
                };
            })
            .OrderByDescending(x => x.NetBilledBaseAmount)
            .ThenBy(x => x.ICode, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var bySalesman = BuildLeakageRollup(
            prepared,
            x => x.SalesmanCode,
            key => key != BlankLabel && repNames.TryGetValue(key, out var name) ? name : null);

        var byCustomer = BuildLeakageRollup(
            prepared,
            x => x.CustCode,
            key => prepared.FirstOrDefault(p => string.Equals(p.CustCode, key, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(p.CustName))?.CustName);

        var bySource = prepared
            .GroupBy(x => x.EffectiveSourceKey, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var count = g.Count();
                var amount = Money(g.Sum(x => x.NetBase));
                return new SaPricingSourceMixRow
                {
                    SourceKey = g.Key,
                    SourceLabel = DescribeEffectiveSource(g.Key),
                    LineCount = count,
                    LineSharePercent = RoundPct(count, totalLines),
                    NetBilledBaseAmount = amount,
                    AmountSharePercent = totalNetBase > 0m
                        ? Math.Round(amount / totalNetBase * 100m, 2, MidpointRounding.AwayFromZero)
                        : 0m
                };
            })
            .OrderByDescending(x => x.NetBilledBaseAmount)
            .ThenBy(x => x.SourceLabel, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return IvMasterOperationResult<SaPriceAnalysisResult>.Ok(new SaPriceAnalysisResult
        {
            Totals = totals,
            Items = items,
            BySalesman = bySalesman,
            ByCustomer = byCustomer,
            ByPricingSource = bySource
        });
    }

    private static List<SaPriceOverrideLeakageRow> BuildLeakageRollup(
        List<PreparedPriceLine> lines,
        Func<PreparedPriceLine, string> keySelector,
        Func<string, string?> nameResolver)
    {
        return lines
            .GroupBy(keySelector, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var firstKey = g.First();
                var key = keySelector(firstKey);
                var count = g.Count();
                var ovr = g.Count(x => x.IsOverride);
                var topReason = g
                    .Where(x => x.IsOverride && !string.IsNullOrWhiteSpace(x.OverrideReason))
                    .GroupBy(x => x.OverrideReason!, StringComparer.OrdinalIgnoreCase)
                    .OrderByDescending(rg => rg.Count())
                    .ThenBy(rg => rg.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(rg => $"{rg.First().OverrideReason} ({rg.Count()})")
                    .FirstOrDefault();

                return new SaPriceOverrideLeakageRow
                {
                    Key = key,
                    Name = nameResolver(key),
                    TotalLines = count,
                    OverriddenLines = ovr,
                    OverridePercent = RoundPct(ovr, count),
                    NetBilledBaseAmount = Money(g.Sum(x => x.NetBase)),
                    DiscountGiveawayBaseAmount = Money(g.Sum(x => x.DiscountBase)),
                    DownwardOverrideGiveawayBaseAmount = Money(g.Sum(x => x.DownwardOverrideBase)),
                    UpwardOverrideGainBaseAmount = Money(g.Sum(x => x.UpwardOverrideBase)),
                    TopOverrideReason = topReason
                };
            })
            .OrderByDescending(x => x.DownwardOverrideGiveawayBaseAmount + x.DiscountGiveawayBaseAmount)
            .ThenByDescending(x => x.NetBilledBaseAmount)
            .ThenBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static decimal ResolveExclusiveBasisFactor(
        bool isInclusive,
        decimal qty,
        decimal unitPrice,
        decimal exTaxAmount,
        decimal exTaxNet,
        decimal taxAmt)
    {
        if (!isInclusive)
        {
            return 1m;
        }

        var inclusiveGross = qty * unitPrice;
        if (inclusiveGross > PriceEpsilon && exTaxAmount > PriceEpsilon)
        {
            return exTaxAmount / inclusiveGross;
        }

        var inclusiveNet = exTaxNet + taxAmt;
        if (inclusiveNet > PriceEpsilon && exTaxNet > PriceEpsilon)
        {
            return exTaxNet / inclusiveNet;
        }

        return 1m;
    }

    private static decimal? ResolveDefaultPricePerStdUom(
        decimal? sellingPrice,
        string? sellingUom,
        string? stdUom,
        decimal? stdPackSize)
    {
        if (sellingPrice is not decimal price || price <= 0m)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(sellingUom)
            || string.IsNullOrWhiteSpace(stdUom)
            || string.Equals(sellingUom.Trim(), stdUom.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return Math.Round(price, 4, MidpointRounding.AwayFromZero);
        }

        if (stdPackSize is decimal pack && pack > 0m)
        {
            return Math.Round(price / pack, 4, MidpointRounding.AwayFromZero);
        }

        return null;
    }

    private static string ClassifyEffectiveSourceKey(string? pricingSource, bool isOverride)
    {
        if (isOverride)
        {
            return SaPriceAnalysisSourceFilters.ManualOverride;
        }

        var token = (pricingSource ?? string.Empty).Trim().ToUpperInvariant();
        return token switch
        {
            SaPriceAnalysisSourceFilters.CustomerItem => SaPriceAnalysisSourceFilters.CustomerItem,
            SaPriceAnalysisSourceFilters.CustomerPriceList => SaPriceAnalysisSourceFilters.CustomerPriceList,
            SaPriceAnalysisSourceFilters.CustomerGroupPriceList => SaPriceAnalysisSourceFilters.CustomerGroupPriceList,
            SaPriceAnalysisSourceFilters.ItemDefault => SaPriceAnalysisSourceFilters.ItemDefault,
            _ => SaPriceAnalysisSourceFilters.ManualNoSystemSource
        };
    }

    public static string DescribeEffectiveSource(string? sourceKey) =>
        (sourceKey ?? string.Empty).Trim().ToUpperInvariant() switch
        {
            SaPriceAnalysisSourceFilters.CustomerItem => "Customer special price",
            SaPriceAnalysisSourceFilters.CustomerPriceList => "Customer price list",
            SaPriceAnalysisSourceFilters.CustomerGroupPriceList => "Customer group price list",
            SaPriceAnalysisSourceFilters.ItemDefault => "Item default price",
            SaPriceAnalysisSourceFilters.ManualOverride => "Manual override",
            _ => "Manual / unrecorded source"
        };

    private static decimal RoundPct(int numerator, int denominator) =>
        denominator <= 0 ? 0m : Math.Round((decimal)numerator / denominator * 100m, 2, MidpointRounding.AwayFromZero);

    private sealed class PreparedPriceLine
    {
        public string ICode { get; init; } = string.Empty;
        public string? IDesc { get; init; }
        public string? ClassCode { get; init; }
        public string? Brand { get; init; }
        public string? StdUom { get; init; }
        public decimal? MasterSellingPrice { get; init; }
        public string? MasterSellingUom { get; init; }
        public string? MasterStdUom { get; init; }
        public decimal? MasterStdPackSize { get; init; }
        public string CustCode { get; init; } = string.Empty;
        public string? CustName { get; init; }
        public string SalesmanCode { get; init; } = string.Empty;
        public decimal StdQty { get; init; }
        public decimal GrossBase { get; init; }
        public decimal NetBase { get; init; }
        public decimal DiscountBase { get; init; }
        public bool IsFoc { get; init; }
        public bool IsOverride { get; init; }
        public decimal DownwardOverrideBase { get; init; }
        public decimal UpwardOverrideBase { get; init; }
        public string? OverrideReason { get; init; }
        public string EffectiveSourceKey { get; init; } = string.Empty;
    }
}
