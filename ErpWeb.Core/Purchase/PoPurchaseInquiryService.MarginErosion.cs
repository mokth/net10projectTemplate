using ErpWeb.Core.Inventory;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Planning;
using ErpWeb.Model.Entities.Purchase;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Purchase;

/// <summary>
/// Phase 3.2 — Selling Price &amp; BOM Gross-Margin Erosion Watchlist.
/// Read-only analytical projection comparing latest MYR/Base-UOM purchase cost against
/// IvStockMaster / active IvCustPrice selling prices and active PrBomHdr material roll-ups.
/// Requires both ACCESS and VIEW_COST.
/// </summary>
public sealed partial class PoPurchaseInquiryService
{
    private const decimal ErosionDropThresholdPts = -3m;

    public async Task<IvMasterOperationResult<PoInquiryPage<PoTradingMarginErosionRow>>> GetTradingMarginErosionAsync(
        string menuCode,
        PoInquiryQuery query,
        CancellationToken cancellationToken = default)
    {
        var gate = await GateWithViewCostAsync(menuCode, cancellationToken);
        if (!gate.Succeeded)
        {
            return Fail<PoInquiryPage<PoTradingMarginErosionRow>>(gate);
        }

        var prepared = query ?? new PoInquiryQuery();
        var (skip, take) = Page(prepared);

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var rows = await BuildTradingMarginRowsAsync(db, gate.CompanyCode!, gate.BranchCode!, prepared, cancellationToken);

        var preset = Normalize(prepared.WorkbenchPreset) ?? PoInquiryWorkbenchPresets.AtRiskMargin;
        var filtered = ApplyMarginPreset(rows, preset)
            .OrderBy(x => x.CurrentGrossMarginPct)
            .ThenBy(x => x.MarginDropPts ?? 0m)
            .ThenBy(x => x.ICode, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return IvMasterOperationResult<PoInquiryPage<PoTradingMarginErosionRow>>.Ok(
            new PoInquiryPage<PoTradingMarginErosionRow>
            {
                TotalCount = filtered.Count,
                Rows = filtered.Skip(skip).Take(take).ToList()
            });
    }

    public async Task<IvMasterOperationResult<PoInquiryPage<PoBomMarginImpactRow>>> GetBomMarginImpactAsync(
        string menuCode,
        PoInquiryQuery query,
        CancellationToken cancellationToken = default)
    {
        var gate = await GateWithViewCostAsync(menuCode, cancellationToken);
        if (!gate.Succeeded)
        {
            return Fail<PoInquiryPage<PoBomMarginImpactRow>>(gate);
        }

        var prepared = query ?? new PoInquiryQuery();
        var (skip, take) = Page(prepared);

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var rows = await BuildBomMarginRowsAsync(db, gate.CompanyCode!, gate.BranchCode!, prepared, cancellationToken);

        var preset = Normalize(prepared.WorkbenchPreset) ?? PoInquiryWorkbenchPresets.AtRiskMargin;
        var filtered = ApplyBomMarginPreset(rows, preset)
            .OrderByDescending(x => x.BomCostDeltaMyr ?? decimal.MinValue)
            .ThenBy(x => x.FgMaterialMarginPct ?? decimal.MaxValue)
            .ThenBy(x => x.ProdCode, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return IvMasterOperationResult<PoInquiryPage<PoBomMarginImpactRow>>.Ok(
            new PoInquiryPage<PoBomMarginImpactRow>
            {
                TotalCount = filtered.Count,
                Rows = filtered.Skip(skip).Take(take).ToList()
            });
    }

    public async Task<IvMasterOperationResult<PoMarginErosionSummary>> GetMarginErosionSummaryAsync(
        string menuCode,
        PoInquiryQuery query,
        CancellationToken cancellationToken = default)
    {
        var gate = await GateWithViewCostAsync(menuCode, cancellationToken);
        if (!gate.Succeeded)
        {
            return Fail<PoMarginErosionSummary>(gate);
        }

        var prepared = query ?? new PoInquiryQuery();
        var target = NormalizeTargetMargin(prepared.TargetMarginPct);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var trading = await BuildTradingMarginRowsAsync(db, gate.CompanyCode!, gate.BranchCode!, prepared, cancellationToken);
        var boms = await BuildBomMarginRowsAsync(db, gate.CompanyCode!, gate.BranchCode!, prepared, cancellationToken);

        return IvMasterOperationResult<PoMarginErosionSummary>.Ok(new PoMarginErosionSummary
        {
            EvaluatedSkuCount = trading.Count,
            NegativeMarginCount = trading.Count(x => x.AlertLevel == PoMarginAlertLevels.NegativeMargin),
            BelowTargetCount = trading.Count(x => x.AlertLevel == PoMarginAlertLevels.BelowTarget),
            ErodedCount = trading.Count(x => x.AlertLevel == PoMarginAlertLevels.Eroded),
            AtRiskBomCount = boms.Count(x => x.AlertLevel != PoMarginAlertLevels.Healthy),
            TargetMarginPct = target
        });
    }

    private static async Task<List<PoTradingMarginErosionRow>> BuildTradingMarginRowsAsync(
        AppDbContext db,
        string company,
        string branch,
        PoInquiryQuery query,
        CancellationToken cancellationToken)
    {
        var asOf = (query.AsOfDate ?? DateTime.Today).Date;
        var targetMargin = NormalizeTargetMargin(query.TargetMarginPct);
        var costLookup = await LoadLatestAndPriorItemCostsAsync(db, company, branch, query, asOf, cancellationToken);
        if (costLookup.Count == 0)
        {
            return [];
        }

        var itemCodes = costLookup.Keys.ToArray();
        var stockItems = await db.IvStockMasters.AsNoTracking()
            .Where(s => s.CompanyCode == company && s.IsActive && itemCodes.Contains(s.ICode))
            .Select(s => new { s.ICode, s.IDesc, s.StdUom, s.SellingPrice })
            .ToListAsync(cancellationToken);

        var custPrices = await db.IvCustPrices.AsNoTracking()
            .Where(p => p.CompanyCode == company
                        && itemCodes.Contains(p.ICode)
                        && p.SellingPrice != null
                        && p.SellingPrice > 0m
                        && p.ValidFrom <= asOf
                        && (p.ValidTo == null || p.ValidTo >= asOf)
                        && (p.CurrencyCode == null || p.CurrencyCode == string.Empty || p.CurrencyCode == "MYR"))
            .Select(p => new { p.ICode, p.UOM, Price = p.SellingPrice!.Value })
            .ToListAsync(cancellationToken);

        var minListPriceByItemUom = custPrices
            .GroupBy(x => (x.ICode.Trim().ToUpperInvariant(), x.UOM.Trim().ToUpperInvariant()))
            .ToDictionary(g => g.Key, g => g.Min(x => x.Price));

        var rows = new List<PoTradingMarginErosionRow>();
        foreach (var item in stockItems)
        {
            var code = item.ICode.Trim();
            if (!costLookup.TryGetValue(code, out var cost))
            {
                continue;
            }

            var stdUom = Normalize(item.StdUom)?.ToUpperInvariant() ?? cost.StdUom;
            if (!string.Equals(stdUom, cost.StdUom, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            decimal? masterSell = item.SellingPrice is > 0m ? item.SellingPrice.Value : null;
            decimal? listSell = minListPriceByItemUom.TryGetValue((code.ToUpperInvariant(), stdUom), out var lp) ? lp : null;

            decimal? effectiveSell = (masterSell, listSell) switch
            {
                (decimal m, decimal l) => Math.Min(m, l),
                (decimal m, null) => m,
                (null, decimal l) => l,
                _ => null
            };
            if (effectiveSell is not decimal sell || sell <= 0m)
            {
                continue;
            }

            var marginMyr = decimal.Round(sell - cost.LatestCostMyr, PriceDecimals, MidpointRounding.AwayFromZero);
            var marginPct = decimal.Round((marginMyr / sell) * 100m, 2, MidpointRounding.AwayFromZero);
            decimal? priorMarginPct = cost.PriorCostMyr is decimal pc
                ? decimal.Round(((sell - pc) / sell) * 100m, 2, MidpointRounding.AwayFromZero)
                : null;
            decimal? dropPts = priorMarginPct is decimal pm
                ? decimal.Round(marginPct - pm, 2, MidpointRounding.AwayFromZero)
                : null;
            var costChangePct = PoPriceNormalizationCalc.ComputeVariancePct(cost.LatestCostMyr, cost.PriorCostMyr);

            var alert = ResolveMarginAlert(marginPct, dropPts, targetMargin);

            rows.Add(new PoTradingMarginErosionRow
            {
                ICode = code,
                IDesc = item.IDesc ?? cost.IDesc,
                StdUom = stdUom,
                MasterSellingPriceMyr = masterSell,
                MinListSellingPriceMyr = listSell,
                EffectiveSellingPriceMyr = sell,
                LatestPurchaseCostMyr = cost.LatestCostMyr,
                LatestPurchaseDate = cost.LatestDocDate,
                LatestSupplierCode = cost.LatestVendorCode,
                PriorPurchaseCostMyr = cost.PriorCostMyr,
                CostChangePct = costChangePct,
                CurrentGrossMarginMyr = marginMyr,
                CurrentGrossMarginPct = marginPct,
                PriorGrossMarginPct = priorMarginPct,
                MarginDropPts = dropPts,
                AlertLevel = alert
            });
        }

        return rows;
    }

    private static async Task<List<PoBomMarginImpactRow>> BuildBomMarginRowsAsync(
        AppDbContext db,
        string company,
        string branch,
        PoInquiryQuery query,
        CancellationToken cancellationToken)
    {
        var asOf = (query.AsOfDate ?? DateTime.Today).Date;
        var targetMargin = NormalizeTargetMargin(query.TargetMarginPct);
        var itemFilter = Normalize(query.ItemCode);
        var searchFilter = Normalize(query.SearchText);

        var activeBoms = await db.PrBomHdrs.AsNoTracking()
            .Include(b => b.Lines)
            .Where(b => b.CompanyCode == company
                        && b.Status == PrBomStatuses.Active
                        && b.BaseQty > 0m)
            .OrderByDescending(b => b.IsDefaultDefinition)
            .ThenByDescending(b => b.Version)
            .ToListAsync(cancellationToken);

        // Keep one active revision per (ProdCode, DefinitionCode).
        var latestBoms = activeBoms
            .GroupBy(b => (b.ProdCode.Trim().ToUpperInvariant(), b.DefinitionCode.Trim().ToUpperInvariant()))
            .Select(g => g.First())
            .ToList();

        if (latestBoms.Count == 0)
        {
            return [];
        }

        // Load latest and prior purchase costs for all component items referenced by active BOMs.
        var componentCodes = latestBoms
            .SelectMany(b => b.Lines)
            .Where(l => !string.IsNullOrWhiteSpace(l.ICode))
            .Select(l => l.ICode.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (componentCodes.Length == 0)
        {
            return [];
        }

        var unboundedCostQuery = new PoInquiryQuery
        {
            DateFrom = query.DateFrom,
            DateTo = query.DateTo,
            BaselineMonths = query.BaselineMonths,
            AsOfDate = asOf
        };
        var costLookup = await LoadLatestAndPriorItemCostsAsync(
            db, company, branch, unboundedCostQuery, asOf, cancellationToken, restrictedItemCodes: componentCodes);

        var prodCodes = latestBoms.Select(b => b.ProdCode.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var allItemCodes = prodCodes.Concat(componentCodes).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        var stockMeta = (await db.IvStockMasters.AsNoTracking()
            .Where(s => s.CompanyCode == company && allItemCodes.Contains(s.ICode))
            .Select(s => new { s.ICode, s.IDesc, s.SellingPrice, s.PurchasePrice, s.StdUom })
            .ToListAsync(cancellationToken))
            .GroupBy(s => s.ICode.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var rows = new List<PoBomMarginImpactRow>();
        foreach (var bom in latestBoms)
        {
            var prodCode = bom.ProdCode.Trim();
            stockMeta.TryGetValue(prodCode, out var fgMeta);

            var purchasedLines = bom.Lines
                .Where(l => l.StdQty > 0m && !string.IsNullOrWhiteSpace(l.ICode))
                .ToList();
            if (purchasedLines.Count == 0)
            {
                continue;
            }

            if (itemFilter is not null
                && !string.Equals(prodCode, itemFilter, StringComparison.OrdinalIgnoreCase)
                && !purchasedLines.Any(l => string.Equals(l.ICode.Trim(), itemFilter, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (searchFilter is not null
                && !prodCode.Contains(searchFilter, StringComparison.OrdinalIgnoreCase)
                && !(fgMeta?.IDesc?.Contains(searchFilter, StringComparison.OrdinalIgnoreCase) == true)
                && !purchasedLines.Any(l => l.ICode.Contains(searchFilter, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            decimal currentMatCost = 0m;
            decimal priorMatCost = 0m;
            bool anyPriorCost = false;
            int pricedCount = 0;
            string? topDriverItem = null;
            decimal topDriverDelta = 0m;

            foreach (var comp in purchasedLines)
            {
                var compCode = comp.ICode.Trim();
                var qtyPerFg = (comp.StdQty / bom.BaseQty) * (1m + (Math.Max(0m, comp.ScrapPercent) / 100m));

                decimal? compCurrent = null;
                decimal? compPrior = null;

                if (costLookup.TryGetValue(compCode, out var cInfo))
                {
                    compCurrent = cInfo.LatestCostMyr;
                    compPrior = cInfo.PriorCostMyr;
                }
                else if (stockMeta.TryGetValue(compCode, out var cMeta) && cMeta.PurchasePrice is > 0m)
                {
                    compCurrent = cMeta.PurchasePrice.Value;
                    compPrior = cMeta.PurchasePrice.Value;
                }

                if (compCurrent is not decimal cc)
                {
                    continue;
                }

                pricedCount++;
                var curContrib = qtyPerFg * cc;
                currentMatCost += curContrib;

                var priorUnit = compPrior ?? cc;
                if (compPrior.HasValue)
                {
                    anyPriorCost = true;
                }

                var priorContrib = qtyPerFg * priorUnit;
                priorMatCost += priorContrib;

                var deltaContrib = curContrib - priorContrib;
                if (deltaContrib > topDriverDelta)
                {
                    topDriverDelta = deltaContrib;
                    topDriverItem = compCode;
                }
            }

            if (pricedCount == 0)
            {
                continue;
            }

            currentMatCost = decimal.Round(currentMatCost, PriceDecimals, MidpointRounding.AwayFromZero);
            decimal? priorTotal = anyPriorCost ? decimal.Round(priorMatCost, PriceDecimals, MidpointRounding.AwayFromZero) : null;
            decimal? deltaTotal = priorTotal is decimal pt ? decimal.Round(currentMatCost - pt, PriceDecimals, MidpointRounding.AwayFromZero) : null;
            decimal? bomChangePct = PoPriceNormalizationCalc.ComputeVariancePct(currentMatCost, priorTotal);
            decimal? fgSell = fgMeta?.SellingPrice is > 0m ? fgMeta.SellingPrice.Value : null;
            decimal? fgMarginPct = fgSell is decimal fs && fs > 0m
                ? decimal.Round(((fs - currentMatCost) / fs) * 100m, 2, MidpointRounding.AwayFromZero)
                : null;
            decimal? priorFgMarginPct = fgSell is decimal fs2 && fs2 > 0m && priorTotal is decimal pt2
                ? decimal.Round(((fs2 - pt2) / fs2) * 100m, 2, MidpointRounding.AwayFromZero)
                : null;
            decimal? marginDropPts = fgMarginPct is decimal cm && priorFgMarginPct is decimal pm
                ? decimal.Round(cm - pm, 2, MidpointRounding.AwayFromZero)
                : null;

            string alert;
            if (fgMarginPct is decimal mPct)
            {
                alert = ResolveMarginAlert(mPct, marginDropPts, targetMargin);
            }
            else if (bomChangePct is >= 5m)
            {
                alert = PoMarginAlertLevels.Eroded;
            }
            else
            {
                alert = PoMarginAlertLevels.Healthy;
            }

            rows.Add(new PoBomMarginImpactRow
            {
                ProdCode = prodCode,
                ProdDesc = fgMeta?.IDesc,
                DefinitionCode = bom.DefinitionCode,
                BaseUom = bom.BaseUom ?? fgMeta?.StdUom,
                TotalComponents = purchasedLines.Count,
                PricedComponents = pricedCount,
                FgSellingPriceMyr = fgSell,
                CurrentBomMaterialCostMyr = currentMatCost,
                PriorBomMaterialCostMyr = priorTotal,
                BomCostDeltaMyr = deltaTotal,
                BomCostChangePct = bomChangePct,
                FgMaterialMarginPct = fgMarginPct,
                TopCostDriverItem = topDriverItem,
                TopCostDriverDeltaMyr = topDriverDelta > 0m ? decimal.Round(topDriverDelta, PriceDecimals, MidpointRounding.AwayFromZero) : null,
                AlertLevel = alert
            });
        }

        return rows;
    }

    private static async Task<Dictionary<string, ItemCostSnapshot>> LoadLatestAndPriorItemCostsAsync(
        AppDbContext db,
        string company,
        string branch,
        PoInquiryQuery query,
        DateTime asOf,
        CancellationToken cancellationToken,
        string[]? restrictedItemCodes = null)
    {
        var periodFrom = (query.DateFrom ?? asOf.AddMonths(-6)).Date;
        var periodTo = (query.DateTo ?? asOf).Date;
        if (periodTo < periodFrom)
        {
            periodTo = periodFrom;
        }

        var baselineMonths = Math.Clamp(query.BaselineMonths <= 0 ? 3 : query.BaselineMonths, 1, 24);
        var baselineFrom = periodFrom.AddMonths(-baselineMonths);
        var toExclusive = periodTo.AddDays(1);

        var itemFilter = restrictedItemCodes is null ? Normalize(query.ItemCode) : null;
        var suppFilter = restrictedItemCodes is null ? Normalize(query.SuppCode) : null;
        var searchFilter = restrictedItemCodes is null ? Normalize(query.SearchText) : null;

        var invQuery =
            from h in db.PoInvoices.AsNoTracking()
            from l in h.Details
            where h.CompanyCode == company
                  && h.BranchCode == branch
                  && h.DeletedAtUtc == null
                  && h.Status == PoInvoiceStatuses.Posted
                  && h.Type == PoInvoiceTypes.Invoice
                  && h.DocDate >= baselineFrom
                  && h.DocDate < toExclusive
                  && h.CurrRate > 0m
                  && l.Qty > 0m
                  && l.ICode != null
                  && l.ICode != string.Empty
            select new
            {
                h.DocNo,
                h.DocDate,
                h.VendorCode,
                h.CurrRate,
                l.Line,
                l.ICode,
                l.IDesc,
                l.Qty,
                l.StdQty,
                l.StdCustPsize,
                l.SellingUom,
                l.StdUom,
                l.NetAmount
            };

        if (restrictedItemCodes is not null)
        {
            invQuery = invQuery.Where(x => restrictedItemCodes.Contains(x.ICode));
        }

        if (itemFilter is not null)
        {
            invQuery = invQuery.Where(x => x.ICode == itemFilter);
        }

        if (suppFilter is not null)
        {
            invQuery = invQuery.Where(x => x.VendorCode == suppFilter);
        }

        if (searchFilter is not null)
        {
            invQuery = invQuery.Where(x =>
                x.ICode.Contains(searchFilter)
                || (x.IDesc != null && x.IDesc.Contains(searchFilter)));
        }

        var raw = await invQuery.ToListAsync(cancellationToken);
        if (raw.Count == 0)
        {
            return new Dictionary<string, ItemCostSnapshot>(StringComparer.OrdinalIgnoreCase);
        }

        var cnLookup = await LoadLinkedCreditNotesAsync(
            db,
            company,
            branch,
            raw.Select(x => x.DocNo).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            cancellationToken);

        var samples = new List<(string ICode, string? IDesc, string StdUom, string VendorCode, DateTime DocDate, string DocNo, short Line, decimal StdQty, decimal LocalSpend, decimal LocalUnit)>();
        foreach (var r in raw)
        {
            var effStdQty = PoPriceNormalizationCalc.ResolveEffectiveStdQty(
                r.Qty, r.StdQty, r.StdCustPsize, r.SellingUom, r.StdUom);
            var stdUom = Normalize(r.StdUom) ?? Normalize(r.SellingUom);
            if (effStdQty is not decimal sq || sq <= 0m || stdUom is null)
            {
                continue;
            }

            cnLookup.TryGetValue($"{r.DocNo.Trim().ToUpperInvariant()}|{r.Line}", out var cn);
            var effectiveNet = Math.Max(0m, r.NetAmount - cn.CnNet);
            var localSpend = effectiveNet * r.CurrRate;
            var localUnit = decimal.Round(localSpend / sq, PriceDecimals, MidpointRounding.AwayFromZero);

            samples.Add((r.ICode.Trim(), r.IDesc, stdUom.ToUpperInvariant(), r.VendorCode.Trim(), r.DocDate.Date, r.DocNo, r.Line, sq, localSpend, localUnit));
        }

        var dict = new Dictionary<string, ItemCostSnapshot>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in samples.GroupBy(x => x.ICode, StringComparer.OrdinalIgnoreCase))
        {
            var ordered = group
                .OrderByDescending(x => x.DocDate)
                .ThenByDescending(x => x.DocNo)
                .ThenByDescending(x => x.Line)
                .ToList();

            var latest = ordered[0];
            var priorSamples = ordered.Where(x => x.DocDate < periodFrom && x.StdUom == latest.StdUom).ToList();
            decimal? priorCost = null;
            if (priorSamples.Count > 0)
            {
                var pQty = priorSamples.Sum(x => x.StdQty);
                var pSpend = priorSamples.Sum(x => x.LocalSpend);
                if (pQty > 0m)
                {
                    priorCost = decimal.Round(pSpend / pQty, PriceDecimals, MidpointRounding.AwayFromZero);
                }
            }
            else if (ordered.Count > 1 && ordered[1].StdUom == latest.StdUom)
            {
                priorCost = ordered[1].LocalUnit;
            }

            dict[group.Key] = new ItemCostSnapshot(
                latest.ICode,
                latest.IDesc,
                latest.StdUom,
                latest.VendorCode,
                latest.DocDate,
                latest.LocalUnit,
                priorCost);
        }

        return dict;
    }

    private static string ResolveMarginAlert(decimal marginPct, decimal? marginDropPts, decimal targetMarginPct)
    {
        if (marginPct <= 0m)
        {
            return PoMarginAlertLevels.NegativeMargin;
        }

        if (marginPct < targetMarginPct)
        {
            return PoMarginAlertLevels.BelowTarget;
        }

        if (marginDropPts is <= ErosionDropThresholdPts)
        {
            return PoMarginAlertLevels.Eroded;
        }

        return PoMarginAlertLevels.Healthy;
    }

    private static decimal NormalizeTargetMargin(decimal target) =>
        target <= 0m ? 15m : (target >= 95m ? 95m : target);

    private static IEnumerable<PoTradingMarginErosionRow> ApplyMarginPreset(
        IEnumerable<PoTradingMarginErosionRow> rows,
        string preset) => preset.ToUpperInvariant() switch
        {
            PoInquiryWorkbenchPresets.AtRiskMargin => rows.Where(x => x.AlertLevel != PoMarginAlertLevels.Healthy),
            PoInquiryWorkbenchPresets.NegativeMargin => rows.Where(x => x.AlertLevel == PoMarginAlertLevels.NegativeMargin),
            PoInquiryWorkbenchPresets.BelowTargetMargin => rows.Where(x => x.AlertLevel == PoMarginAlertLevels.BelowTarget),
            PoInquiryWorkbenchPresets.ErodedMargin => rows.Where(x => x.AlertLevel == PoMarginAlertLevels.Eroded),
            _ => rows
        };

    private static IEnumerable<PoBomMarginImpactRow> ApplyBomMarginPreset(
        IEnumerable<PoBomMarginImpactRow> rows,
        string preset) => preset.ToUpperInvariant() switch
        {
            PoInquiryWorkbenchPresets.AtRiskMargin => rows.Where(x => x.AlertLevel != PoMarginAlertLevels.Healthy),
            PoInquiryWorkbenchPresets.NegativeMargin => rows.Where(x => x.AlertLevel == PoMarginAlertLevels.NegativeMargin),
            PoInquiryWorkbenchPresets.BelowTargetMargin => rows.Where(x => x.AlertLevel == PoMarginAlertLevels.BelowTarget),
            PoInquiryWorkbenchPresets.ErodedMargin => rows.Where(x => x.AlertLevel == PoMarginAlertLevels.Eroded),
            _ => rows
        };

    private sealed record ItemCostSnapshot(
        string ICode,
        string? IDesc,
        string StdUom,
        string LatestVendorCode,
        DateTime LatestDocDate,
        decimal LatestCostMyr,
        decimal? PriorCostMyr);
}
