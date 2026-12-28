using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Services;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Purchase;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Purchase;

/// <summary>
/// Pure fail-closed price normalization math for Malaysian SME multi-UOM, multi-currency,
/// discount, FOC, and linked credit-note purchase price comparisons.
/// </summary>
public static class PoPriceNormalizationCalc
{
    private const int UnitPriceDecimals = 6;
    private const int PctDecimals = 2;

    public static decimal? ResolveEffectiveStdQty(
        decimal qty,
        decimal stdQty,
        decimal packSize,
        string? purchaseUom,
        string? stdUom)
    {
        if (stdQty > 0m)
        {
            return stdQty;
        }

        if (qty <= 0m)
        {
            return null;
        }

        if (packSize > 0m)
        {
            var computed = qty * packSize;
            return computed > 0m ? decimal.Round(computed, 4, MidpointRounding.AwayFromZero) : null;
        }

        var pUom = Normalize(purchaseUom);
        var sUom = Normalize(stdUom);
        if (pUom is null || sUom is null || string.Equals(pUom, sUom, StringComparison.OrdinalIgnoreCase))
        {
            return qty;
        }

        return null;
    }

    public static decimal? ComputeUnitPrice(decimal netAmount, decimal? divisorQty)
    {
        if (divisorQty is not decimal q || q <= 0m)
        {
            return null;
        }

        return decimal.Round(netAmount / q, UnitPriceDecimals, MidpointRounding.AwayFromZero);
    }

    public static decimal? ComputeLocalUnitPrice(decimal netAmount, decimal currRate, decimal? effectiveStdQty)
    {
        if (currRate <= 0m || effectiveStdQty is not decimal q || q <= 0m)
        {
            return null;
        }

        return decimal.Round((netAmount * currRate) / q, UnitPriceDecimals, MidpointRounding.AwayFromZero);
    }

    public static decimal? ResolveAgreedStdUnitPrice(
        decimal? unitPrice,
        decimal packSize,
        string? purUom,
        string? itemStdUom)
    {
        if (unitPrice is not decimal p || p < 0m)
        {
            return null;
        }

        if (packSize > 0m)
        {
            return decimal.Round(p / packSize, UnitPriceDecimals, MidpointRounding.AwayFromZero);
        }

        var vUom = Normalize(purUom);
        var sUom = Normalize(itemStdUom);
        if (vUom is null || sUom is null || string.Equals(vUom, sUom, StringComparison.OrdinalIgnoreCase))
        {
            return decimal.Round(p, UnitPriceDecimals, MidpointRounding.AwayFromZero);
        }

        return null;
    }

    public static decimal? ComputeVariancePct(decimal? candidatePrice, decimal? referencePrice)
    {
        if (candidatePrice is not decimal cand || referencePrice is not decimal reference || reference <= 0m)
        {
            return null;
        }

        return decimal.Round(((cand - reference) / reference) * 100m, PctDecimals, MidpointRounding.AwayFromZero);
    }

    public static bool IsVendorItemActive(string? status)
    {
        var s = Normalize(status);
        return s is null
            || string.Equals(s, "ACTIVE", StringComparison.OrdinalIgnoreCase)
            || string.Equals(s, "A", StringComparison.OrdinalIgnoreCase)
            || string.Equals(s, "Y", StringComparison.OrdinalIgnoreCase);
    }

    private static string? Normalize(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

/// <summary>
/// Read-only purchase price benchmark resolver over <see cref="PoVendorByItem"/> and posted
/// <see cref="PoInvoice"/> evidence. Strictly gated by <see cref="PermissionCodes.ViewCost"/>.
/// </summary>
public sealed class PoPriceBenchmarkService : IPoPriceBenchmarkService
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IInventoryTenantContext _tenant;
    private readonly IAccessRightService _accessRights;
    private readonly ICurrentDateService _dates;

    public PoPriceBenchmarkService(
        IDbContextFactory<AppDbContext> dbFactory,
        IInventoryTenantContext tenant,
        IAccessRightService accessRights,
        ICurrentDateService dates)
    {
        _dbFactory = dbFactory;
        _tenant = tenant;
        _accessRights = accessRights;
        _dates = dates;
    }

    public async Task<PoItemPriceBenchmark> GetItemBenchmarkAsync(
        string menuCode,
        PoPriceBenchmarkRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var itemCode = Clean(request.ItemCode);
        if (itemCode is null)
        {
            return new PoItemPriceBenchmark();
        }

        var scope = _tenant.TryBranchScope();
        if (scope is null || string.IsNullOrWhiteSpace(scope.BranchCode))
        {
            return new PoItemPriceBenchmark { ItemCode = itemCode, CostHidden = true };
        }

        var menu = Clean(menuCode) ?? MenuCodes.PurchaseOrder;
        if (!await _accessRights.CanAsync(menu, PermissionCodes.ViewCost, cancellationToken))
        {
            return new PoItemPriceBenchmark { ItemCode = itemCode, CostHidden = true };
        }

        var asOf = (request.AsOfDate ?? _dates.Today).Date;
        var vendorCode = Clean(request.VendorCode);
        var purUom = Clean(request.PurchaseUom);
        var stdUom = Clean(request.StdUom);

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var vendorItems = vendorCode is null
            ? []
            : await db.PoVendorByItems.AsNoTracking()
                .Where(x => x.CompanyCode == scope.CompanyCode
                            && x.ICode == itemCode
                            && x.Vendor == vendorCode
                            && (x.BranchCode == scope.BranchCode || x.BranchCode == null || x.BranchCode == string.Empty))
                .ToListAsync(cancellationToken);

        var agreed = ResolveBestVendorItem(vendorItems, scope.BranchCode, purUom, stdUom);
        var historyPoints = await LoadHistoryPointsForItemsAsync(
            db, scope.CompanyCode, scope.BranchCode, [itemCode], asOf, cancellationToken);

        var itemHistory = historyPoints.GetValueOrDefault(itemCode) ?? [];
        var lastSameVendor = vendorCode is null
            ? null
            : itemHistory.FirstOrDefault(x => string.Equals(x.VendorCode, vendorCode, StringComparison.OrdinalIgnoreCase));
        var lastAnyVendor = itemHistory.FirstOrDefault();
        var cutoff12M = asOf.AddMonths(-12);
        var lowest12M = SelectLowest12MPoint(itemHistory, cutoff12M, Clean(request.Currency));

        return new PoItemPriceBenchmark
        {
            ItemCode = itemCode,
            CostHidden = false,
            AgreedVendorPrice = agreed,
            LastPaidSameVendor = lastSameVendor,
            LastPaidAnyVendor = lastAnyVendor,
            LowestPaidAnyVendor12M = lowest12M
        };
    }

    public async Task<PoDocumentPriceBenchmarkSummary> EvaluatePoLinesAsync(
        string menuCode,
        string? vendorCode,
        string? currency,
        IReadOnlyList<PoLinePriceCheckInput> lines,
        DateTime? asOfDate = null,
        CancellationToken cancellationToken = default)
    {
        if (lines is null || lines.Count == 0)
        {
            return new PoDocumentPriceBenchmarkSummary { Currency = Clean(currency) };
        }

        var scope = _tenant.TryBranchScope();
        var menu = Clean(menuCode) ?? MenuCodes.PurchaseOrder;
        if (scope is null
            || string.IsNullOrWhiteSpace(scope.BranchCode)
            || !await _accessRights.CanAsync(menu, PermissionCodes.ViewCost, cancellationToken))
        {
            return new PoDocumentPriceBenchmarkSummary
            {
                CostHidden = true,
                Currency = Clean(currency)
            };
        }

        var cleanVendor = Clean(vendorCode);
        var cleanCurrency = Clean(currency);
        var asOf = (asOfDate ?? _dates.Today).Date;
        var cutoff12M = asOf.AddMonths(-12);

        var distinctItems = lines
            .Select(x => Clean(x.ItemCode))
            .Where(x => x is not null)
            .Select(x => x!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (distinctItems.Length == 0)
        {
            return new PoDocumentPriceBenchmarkSummary { Currency = cleanCurrency };
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var vendorItems = cleanVendor is null
            ? []
            : await db.PoVendorByItems.AsNoTracking()
                .Where(x => x.CompanyCode == scope.CompanyCode
                            && x.Vendor == cleanVendor
                            && x.ICode != null
                            && distinctItems.Contains(x.ICode)
                            && (x.BranchCode == scope.BranchCode || x.BranchCode == null || x.BranchCode == string.Empty))
                .ToListAsync(cancellationToken);

        var vendorItemsByCode = vendorItems
            .Where(x => !string.IsNullOrWhiteSpace(x.ICode))
            .GroupBy(x => x.ICode!.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<PoVendorByItem>)g.ToList(), StringComparer.OrdinalIgnoreCase);

        var historyByCode = await LoadHistoryPointsForItemsAsync(
            db, scope.CompanyCode, scope.BranchCode, distinctItems, asOf, cancellationToken);

        var evaluations = new List<PoLinePriceEvaluation>(lines.Count);
        int aboveCount = 0;
        int belowCount = 0;
        int toleranceBreachCount = 0;
        int firstBuyCount = 0;
        decimal extraSpend = 0m;

        foreach (var line in lines)
        {
            var iCode = Clean(line.ItemCode);
            if (iCode is null)
            {
                continue;
            }

            var candidateStdQty = PoPriceNormalizationCalc.ResolveEffectiveStdQty(
                line.PurchaseQty, line.StdQty, line.PackSize, line.PurchaseUom, line.StdUom) ?? 0m;
            var candidateStdPrice = candidateStdQty > 0m
                ? PoPriceNormalizationCalc.ComputeUnitPrice(line.NetAmount, candidateStdQty)
                : null;

            var itemVendorRows = vendorItemsByCode.GetValueOrDefault(iCode) ?? [];
            var agreed = ResolveBestVendorItem(itemVendorRows, scope.BranchCode, Clean(line.PurchaseUom), Clean(line.StdUom));
            var history = historyByCode.GetValueOrDefault(iCode) ?? [];

            var lastSameVendor = cleanVendor is null
                ? null
                : history.FirstOrDefault(x => string.Equals(x.VendorCode, cleanVendor, StringComparison.OrdinalIgnoreCase));
            var lastAnyVendor = history.FirstOrDefault();
            var lowest12M = SelectLowest12MPoint(history, cutoff12M, cleanCurrency);

            // Choose best comparable reference in matching currency (or local MYR if PO currency is MYR).
            var (refSource, refPrice, refCurr, refDate, refVendor) = SelectComparableReference(
                cleanCurrency, line.StdUom, lastSameVendor, agreed, lastAnyVendor);

            var variancePct = PoPriceNormalizationCalc.ComputeVariancePct(candidateStdPrice, refPrice);
            var tolPct = agreed?.PriceTolerancePct ?? 0m;
            var exceedsTol = variancePct is decimal vp && vp > tolPct && refSource != PoPriceReferenceSources.FirstBuy;

            decimal? lineExtraSpend = null;
            if (candidateStdPrice is decimal cand
                && refPrice is decimal reference
                && candidateStdQty > 0m
                && string.Equals(cleanCurrency, refCurr, StringComparison.OrdinalIgnoreCase))
            {
                var delta = PoOrderCalc.RoundMoney((cand - reference) * candidateStdQty);
                lineExtraSpend = delta;
                if (delta > 0m)
                {
                    extraSpend += delta;
                }
            }

            if (refSource == PoPriceReferenceSources.FirstBuy)
            {
                firstBuyCount++;
            }
            else if (variancePct is decimal vPct)
            {
                if (vPct > 0m)
                {
                    aboveCount++;
                }
                else if (vPct < 0m)
                {
                    belowCount++;
                }
            }

            if (exceedsTol)
            {
                toleranceBreachCount++;
            }

            evaluations.Add(new PoLinePriceEvaluation
            {
                LineNo = line.LineNo,
                ItemCode = iCode,
                Description = line.Description,
                CandidatePurchaseQty = line.PurchaseQty,
                CandidatePurchaseUom = Clean(line.PurchaseUom),
                CandidateStdQty = candidateStdQty,
                CandidateStdUom = Clean(line.StdUom),
                CandidateStdUnitPrice = candidateStdPrice,
                CandidateCurrency = cleanCurrency,
                ReferenceSource = refSource,
                ReferenceStdUnitPrice = refPrice,
                ReferenceCurrency = refCurr,
                ReferenceDate = refDate,
                ReferenceVendorCode = refVendor,
                VariancePct = variancePct,
                ExtraSpendDocCurrency = lineExtraSpend,
                PriceTolerancePct = tolPct,
                ExceedsTolerance = exceedsTol,
                AgreedStdUnitPrice = agreed?.StdUnitPrice,
                AgreedCurrency = agreed?.Currency,
                Lowest12MLocalStdUnitPrice = lowest12M?.LocalNetStdUnitPrice,
                Lowest12MVendorName = lowest12M?.VendorName ?? lowest12M?.VendorCode,
                PriceOverrideReason = Clean(line.PriceOverrideReason)
            });
        }

        return new PoDocumentPriceBenchmarkSummary
        {
            CostHidden = false,
            EvaluatedLineCount = evaluations.Count,
            AboveReferenceCount = aboveCount,
            BelowReferenceCount = belowCount,
            ExceedsToleranceCount = toleranceBreachCount,
            FirstBuyCount = firstBuyCount,
            EstimatedExtraSpendDocCurrency = PoOrderCalc.RoundMoney(extraSpend),
            Currency = cleanCurrency,
            Lines = evaluations
        };
    }

    private static (string Source, decimal? StdPrice, string? Currency, DateTime? Date, string? Vendor) SelectComparableReference(
        string? candidateCurrency,
        string? candidateStdUom,
        PoHistoricalPricePoint? lastSameVendor,
        PoVendorAgreedPriceQuote? agreed,
        PoHistoricalPricePoint? lastAnyVendor)
    {
        if (TryMatchHistorical(candidateCurrency, candidateStdUom, lastSameVendor, out var p1, out var c1))
        {
            return (PoPriceReferenceSources.LastSameVendor, p1, c1, lastSameVendor!.DocDate, lastSameVendor.VendorCode);
        }

        if (agreed?.StdUnitPrice is decimal ap && ap > 0m
            && (candidateCurrency is null || string.Equals(candidateCurrency, agreed.Currency, StringComparison.OrdinalIgnoreCase)))
        {
            return (PoPriceReferenceSources.AgreedVendor, ap, agreed.Currency, null, agreed.VendorCode);
        }

        if (TryMatchHistorical(candidateCurrency, candidateStdUom, lastAnyVendor, out var p2, out var c2))
        {
            return (PoPriceReferenceSources.LastAnyVendor, p2, c2, lastAnyVendor!.DocDate, lastAnyVendor.VendorCode);
        }

        return (PoPriceReferenceSources.FirstBuy, null, null, null, null);
    }

    private static bool TryMatchHistorical(
        string? candidateCurrency,
        string? candidateStdUom,
        PoHistoricalPricePoint? point,
        out decimal? stdPrice,
        out string? resolvedCurrency)
    {
        stdPrice = null;
        resolvedCurrency = null;
        if (point is null)
        {
            return false;
        }

        var cUom = Clean(candidateStdUom);
        var pUom = Clean(point.StdUom);
        if (cUom is not null && pUom is not null && !string.Equals(cUom, pUom, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (point.NetStdUnitPrice is decimal docStd && docStd > 0m
            && (candidateCurrency is null || string.Equals(candidateCurrency, point.Currency, StringComparison.OrdinalIgnoreCase)))
        {
            stdPrice = docStd;
            resolvedCurrency = point.Currency;
            return true;
        }

        if (string.Equals(candidateCurrency, "MYR", StringComparison.OrdinalIgnoreCase)
            && point.LocalNetStdUnitPrice is decimal myrStd && myrStd > 0m)
        {
            stdPrice = myrStd;
            resolvedCurrency = "MYR";
            return true;
        }

        return false;
    }

    private static PoVendorAgreedPriceQuote? ResolveBestVendorItem(
        IReadOnlyList<PoVendorByItem> candidates,
        string branchCode,
        string? purUom,
        string? stdUom)
    {
        if (candidates.Count == 0)
        {
            return null;
        }

        var best = candidates
            .Where(x => PoPriceNormalizationCalc.IsVendorItemActive(x.Status))
            .OrderByDescending(x => string.Equals(Clean(x.BranchCode), branchCode, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(x => purUom is not null && string.Equals(Clean(x.PurUom), purUom, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(x => x.UnitPrice.HasValue && x.UnitPrice.Value > 0m)
            .ThenByDescending(x => x.Id)
            .FirstOrDefault();

        if (best is null || best.UnitPrice is not decimal up)
        {
            return null;
        }

        var tolQty = best.Tolerance < 0m ? 0m : (best.Tolerance > 100m ? 100m : best.Tolerance);
        var tolPrice = best.PriceTolerance < 0m ? 0m : (best.PriceTolerance > 100m ? 100m : best.PriceTolerance);

        return new PoVendorAgreedPriceQuote
        {
            VendorCode = Clean(best.Vendor) ?? string.Empty,
            VendorPartNo = Clean(best.VendorPartNo),
            Currency = Clean(best.Currency),
            UnitPrice = up,
            PurchaseUom = Clean(best.PurUom),
            PackSize = best.PackSize,
            StdUnitPrice = PoPriceNormalizationCalc.ResolveAgreedStdUnitPrice(up, best.PackSize, best.PurUom, stdUom),
            LeadTimeDays = best.LeadTime,
            QtyTolerancePct = tolQty,
            PriceTolerancePct = tolPrice
        };
    }

    private static PoHistoricalPricePoint? SelectLowest12MPoint(
        IReadOnlyList<PoHistoricalPricePoint> orderedHistory,
        DateTime cutoffDate,
        string? preferredCurrency)
    {
        var window = orderedHistory.Where(x => x.DocDate.Date >= cutoffDate && x.EffectiveNetAmount > 0m).ToList();
        if (window.Count == 0)
        {
            return null;
        }

        var withLocal = window.Where(x => x.LocalNetStdUnitPrice is > 0m).ToList();
        if (withLocal.Count > 0)
        {
            return withLocal
                .OrderBy(x => x.LocalNetStdUnitPrice!.Value)
                .ThenByDescending(x => x.DocDate)
                .First();
        }

        if (preferredCurrency is not null)
        {
            return window
                .Where(x => string.Equals(x.Currency, preferredCurrency, StringComparison.OrdinalIgnoreCase)
                            && x.NetStdUnitPrice is > 0m)
                .OrderBy(x => x.NetStdUnitPrice!.Value)
                .ThenByDescending(x => x.DocDate)
                .FirstOrDefault();
        }

        return null;
    }

    private static async Task<Dictionary<string, List<PoHistoricalPricePoint>>> LoadHistoryPointsForItemsAsync(
        AppDbContext db,
        string company,
        string branch,
        IReadOnlyCollection<string> itemCodes,
        DateTime asOfDate,
        CancellationToken cancellationToken)
    {
        var toExclusive = asOfDate.Date.AddDays(1);

        var rawLines = await (
            from h in db.PoInvoices.AsNoTracking()
            from l in h.Details
            where h.CompanyCode == company
                  && h.BranchCode == branch
                  && h.DeletedAtUtc == null
                  && h.Status == PoInvoiceStatuses.Posted
                  && (h.Type == PoInvoiceTypes.Invoice || h.Type == PoInvoiceTypes.CreditNote)
                  && h.DocDate < toExclusive
                  && itemCodes.Contains(l.ICode)
            select new
            {
                h.DocNo,
                h.DocDate,
                h.Type,
                h.InvNo,
                h.VendorCode,
                h.VendorName,
                h.Currency,
                h.CurrRate,
                l.Line,
                l.ICode,
                l.Qty,
                l.SellingUom,
                l.StdQty,
                l.StdUom,
                l.StdCustPsize,
                l.NetAmount,
                l.ReferencedInvoiceLineNo
            })
            .ToListAsync(cancellationToken);

        // Net posted Type=CN price/return rows against their referenced invoice line (InvNo + ReferencedInvoiceLineNo).
        var cnBySourceKey = rawLines
            .Where(x => string.Equals(x.Type, PoInvoiceTypes.CreditNote, StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(x.InvNo)
                        && x.ReferencedInvoiceLineNo.HasValue)
            .GroupBy(x => $"{x.InvNo!.Trim().ToUpperInvariant()}|{x.ReferencedInvoiceLineNo!.Value}", StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => (CnNet: g.Sum(c => Math.Abs(c.NetAmount)), CnCount: g.Count()),
                StringComparer.OrdinalIgnoreCase);

        var result = new Dictionary<string, List<PoHistoricalPricePoint>>(StringComparer.OrdinalIgnoreCase);

        var invLines = rawLines
            .Where(x => string.Equals(x.Type, PoInvoiceTypes.Invoice, StringComparison.OrdinalIgnoreCase)
                        && x.Qty > 0m)
            .OrderByDescending(x => x.DocDate)
            .ThenByDescending(x => x.DocNo)
            .ThenByDescending(x => x.Line);

        foreach (var row in invLines)
        {
            var code = Clean(row.ICode);
            if (code is null)
            {
                continue;
            }

            var sourceKey = $"{row.DocNo.Trim().ToUpperInvariant()}|{row.Line}";
            cnBySourceKey.TryGetValue(sourceKey, out var cnAdj);
            var effectiveNet = Math.Max(0m, row.NetAmount - cnAdj.CnNet);

            var effStdQty = PoPriceNormalizationCalc.ResolveEffectiveStdQty(
                row.Qty, row.StdQty, row.StdCustPsize, row.SellingUom, row.StdUom);
            var stdUom = Clean(row.StdUom) ?? Clean(row.SellingUom);
            var uom = Clean(row.SellingUom) ?? stdUom;

            var point = new PoHistoricalPricePoint
            {
                DocNo = row.DocNo,
                DocDate = row.DocDate,
                VendorCode = Clean(row.VendorCode) ?? string.Empty,
                VendorName = Clean(row.VendorName),
                Qty = row.Qty,
                Uom = uom,
                EffectiveStdQty = effStdQty,
                StdUom = stdUom,
                Currency = Clean(row.Currency),
                CurrRate = row.CurrRate,
                GrossNetAmount = row.NetAmount,
                CreditNoteNetAdjustment = cnAdj.CnNet,
                EffectiveNetAmount = effectiveNet,
                HasCreditNoteAdjustment = cnAdj.CnCount > 0,
                NetUnitPrice = PoPriceNormalizationCalc.ComputeUnitPrice(effectiveNet, row.Qty),
                NetStdUnitPrice = PoPriceNormalizationCalc.ComputeUnitPrice(effectiveNet, effStdQty),
                LocalNetStdUnitPrice = PoPriceNormalizationCalc.ComputeLocalUnitPrice(effectiveNet, row.CurrRate, effStdQty)
            };

            if (!result.TryGetValue(code, out var list))
            {
                list = [];
                result[code] = list;
            }

            list.Add(point);
        }

        return result;
    }

    /// <summary>
    /// Shared authoritative contract-price tolerance check over <see cref="PoVendorByItem"/>.
    /// Used inside both <see cref="PoOrderService"/> (Save/Update/Revise) and
    /// <see cref="ProcurementApprovalService"/> (Submit lock) so both enforce the exact same rule.
    /// Returns null when no active agreed supplier price exists or the line is within tolerance.
    /// </summary>
    public static async Task<PoContractToleranceBreach?> CheckVendorContractToleranceBreachAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        string? vendorCode,
        string? currency,
        string? itemCode,
        string? purchaseUom,
        decimal stdQty,
        string? stdUom,
        decimal netAmount,
        CancellationToken cancellationToken = default)
    {
        var vend = Clean(vendorCode);
        var code = Clean(itemCode);
        if (vend is null || code is null || stdQty <= 0m)
        {
            return null;
        }

        var candidates = await db.PoVendorByItems.AsNoTracking()
            .Where(x => x.CompanyCode == companyCode
                        && x.Vendor == vend
                        && x.ICode == code
                        && (x.BranchCode == branchCode || x.BranchCode == null || x.BranchCode == string.Empty))
            .ToListAsync(cancellationToken);

        var agreed = ResolveBestVendorItem(candidates, branchCode, Clean(purchaseUom), Clean(stdUom));
        // Enforce hard tolerance override only when PriceTolerance % is explicitly configured (> 0).
        if (agreed?.StdUnitPrice is not decimal agreedStd || agreedStd <= 0m || agreed.PriceTolerancePct <= 0m)
        {
            return null;
        }

        var docCurr = Clean(currency);
        if (agreed.Currency is not null && docCurr is not null
            && !string.Equals(agreed.Currency, docCurr, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var candStd = PoPriceNormalizationCalc.ComputeUnitPrice(netAmount, stdQty);
        var varPct = PoPriceNormalizationCalc.ComputeVariancePct(candStd, agreedStd);
        if (varPct is not decimal vp || vp <= agreed.PriceTolerancePct)
        {
            return null;
        }

        return new PoContractToleranceBreach(
            code,
            agreedStd,
            candStd!.Value,
            vp,
            agreed.PriceTolerancePct,
            agreed.Currency ?? docCurr);
    }

    public static async Task<IReadOnlyList<PoContractToleranceBreach>> FindPoContractToleranceBreachesAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        PoOrder header,
        CancellationToken cancellationToken = default)
    {
        var breaches = new List<PoContractToleranceBreach>();
        if (header.Details.Count == 0 || string.IsNullOrWhiteSpace(header.VendCode))
        {
            return breaches;
        }

        foreach (var line in header.Details.OrderBy(d => d.Line))
        {
            var effStdQty = PoPriceNormalizationCalc.ResolveEffectiveStdQty(
                line.PoPurQty, line.PoQty, line.PackSz, line.PurchaseUom, line.StdUom) ?? 0m;
            var breach = await CheckVendorContractToleranceBreachAsync(
                db,
                companyCode,
                branchCode,
                header.VendCode,
                line.CurCode ?? header.CurCode,
                line.ICode,
                line.PurchaseUom,
                effStdQty,
                line.StdUom,
                line.NetAmount,
                cancellationToken);
            if (breach is not null)
            {
                breaches.Add(breach);
            }
        }

        return breaches;
    }

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

public sealed record PoContractToleranceBreach(
    string ItemCode,
    decimal AgreedStdUnitPrice,
    decimal CandidateStdUnitPrice,
    decimal VariancePct,
    decimal TolerancePct,
    string? Currency);
