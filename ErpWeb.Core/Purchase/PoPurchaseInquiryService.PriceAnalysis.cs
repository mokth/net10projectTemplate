using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Purchase;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Purchase;

/// <summary>
/// Purchase Price Analysis — Price Creep Watchlist (MYR spend impact) and Multi-Supplier Item Benchmark.
/// Requires both ACCESS and VIEW_COST on the calling menu.
/// </summary>
public sealed partial class PoPurchaseInquiryService
{
    public async Task<IvMasterOperationResult<PoInquiryPage<PoPriceCreepRow>>> GetPriceCreepWatchlistAsync(
        string menuCode,
        PoInquiryQuery query,
        CancellationToken cancellationToken = default)
    {
        var gate = await GateWithViewCostAsync(menuCode, cancellationToken);
        if (!gate.Succeeded)
        {
            return Fail<PoInquiryPage<PoPriceCreepRow>>(gate);
        }

        var prepared = query ?? new PoInquiryQuery();
        var (skip, take) = Page(prepared);

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var (allRows, _) = await BuildPriceCreepRowsAsync(db, gate.CompanyCode!, gate.BranchCode!, prepared, cancellationToken);

        var preset = Normalize(prepared.WorkbenchPreset) ?? PoInquiryWorkbenchPresets.IncreasesOnly;
        var filtered = ApplyPriceCreepPreset(allRows, preset).ToList();

        var ordered = filtered
            .OrderByDescending(x => x.EstimatedSpendImpactMyr ?? decimal.MinValue)
            .ThenByDescending(x => x.PeriodSpendMyr)
            .ThenBy(x => x.ICode, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return IvMasterOperationResult<PoInquiryPage<PoPriceCreepRow>>.Ok(new PoInquiryPage<PoPriceCreepRow>
        {
            TotalCount = ordered.Count,
            Rows = ordered.Skip(skip).Take(take).ToList()
        });
    }

    public async Task<IvMasterOperationResult<PoPriceCreepSummary>> GetPriceCreepSummaryAsync(
        string menuCode,
        PoInquiryQuery query,
        CancellationToken cancellationToken = default)
    {
        var gate = await GateWithViewCostAsync(menuCode, cancellationToken);
        if (!gate.Succeeded)
        {
            return Fail<PoPriceCreepSummary>(gate);
        }

        var prepared = query ?? new PoInquiryQuery();
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var (_, summary) = await BuildPriceCreepRowsAsync(db, gate.CompanyCode!, gate.BranchCode!, prepared, cancellationToken);
        return IvMasterOperationResult<PoPriceCreepSummary>.Ok(summary);
    }

    public async Task<IvMasterOperationResult<PoInquiryPage<PoSupplierPriceBenchmarkRow>>> GetSupplierPriceBenchmarkAsync(
        string menuCode,
        PoInquiryQuery query,
        CancellationToken cancellationToken = default)
    {
        var gate = await GateWithViewCostAsync(menuCode, cancellationToken);
        if (!gate.Succeeded)
        {
            return Fail<PoInquiryPage<PoSupplierPriceBenchmarkRow>>(gate);
        }

        var prepared = query ?? new PoInquiryQuery();
        var (skip, take) = Page(prepared);
        var company = gate.CompanyCode!;
        var branch = gate.BranchCode!;

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var dateTo = (prepared.DateTo ?? prepared.AsOfDate ?? DateTime.Today).Date;
        var dateFrom = (prepared.DateFrom ?? dateTo.AddMonths(-12)).Date;
        var toExclusive = dateTo.AddDays(1);
        var itemFilter = Normalize(prepared.ItemCode);
        var suppFilter = Normalize(prepared.SuppCode);
        var searchFilter = Normalize(prepared.SearchText);

        var invQuery =
            from h in db.PoInvoices.AsNoTracking()
            from l in h.Details
            where h.CompanyCode == company
                  && h.BranchCode == branch
                  && h.DeletedAtUtc == null
                  && h.Status == PoInvoiceStatuses.Posted
                  && h.Type == PoInvoiceTypes.Invoice
                  && h.DocDate >= dateFrom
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
                h.VendorName,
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
                || (x.IDesc != null && x.IDesc.Contains(searchFilter))
                || x.VendorCode.Contains(searchFilter)
                || (x.VendorName != null && x.VendorName.Contains(searchFilter)));
        }

        var rawLines = await invQuery.ToListAsync(cancellationToken);
        var cnLookup = await LoadLinkedCreditNotesAsync(
            db,
            company,
            branch,
            rawLines.Select(x => x.DocNo).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            cancellationToken);

        var normalizedSamples = new List<NormalizedInvoiceSample>(rawLines.Count);
        foreach (var r in rawLines)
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

            normalizedSamples.Add(new NormalizedInvoiceSample(
                r.ICode.Trim(),
                r.IDesc,
                r.VendorCode.Trim(),
                r.VendorName,
                stdUom.ToUpperInvariant(),
                r.DocDate.Date,
                r.DocNo,
                r.Line,
                sq,
                localSpend,
                localUnit));
        }

        var distinctItems = normalizedSamples
            .Select(x => x.ICode)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (itemFilter is not null && !distinctItems.Contains(itemFilter, StringComparer.OrdinalIgnoreCase))
        {
            distinctItems = [.. distinctItems, itemFilter];
        }

        var vendorItems = distinctItems.Length == 0
            ? []
            : await db.PoVendorByItems.AsNoTracking()
                .Where(x => x.CompanyCode == company
                            && x.ICode != null
                            && distinctItems.Contains(x.ICode)
                            && (x.BranchCode == branch || x.BranchCode == null || x.BranchCode == string.Empty))
                .ToListAsync(cancellationToken);

        if (suppFilter is not null)
        {
            vendorItems = vendorItems
                .Where(x => string.Equals(x.Vendor?.Trim(), suppFilter, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        var distinctSuppliers = normalizedSamples.Select(x => x.VendorCode)
            .Concat(vendorItems.Where(v => !string.IsNullOrWhiteSpace(v.Vendor)).Select(v => v.Vendor!.Trim()))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var supplierProfiles = distinctSuppliers.Length == 0
            ? new Dictionary<string, (string? Name, string? PayTerm)>(StringComparer.OrdinalIgnoreCase)
            : (await db.PoSuppliers.AsNoTracking()
                .Where(s => s.CompanyCode == company && distinctSuppliers.Contains(s.SuppCode))
                .Select(s => new { s.SuppCode, s.SuppName, TermCode = s.PayCode })
                .ToListAsync(cancellationToken))
                .GroupBy(s => s.SuppCode.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => (Name: (string?)g.First().SuppName, PayTerm: g.First().TermCode), StringComparer.OrdinalIgnoreCase);

        var groupedPaid = normalizedSamples
            .GroupBy(x => (
                ICode: x.ICode.ToUpperInvariant(),
                VendorCode: x.VendorCode.ToUpperInvariant(),
                StdUom: x.StdUom.ToUpperInvariant()))
            .ToDictionary(g => g.Key, g => g.ToList());

        var rows = new List<PoSupplierPriceBenchmarkRow>();
        var emittedVendorItems = new HashSet<(string ICode, string VendorCode)>();

        foreach (var kv in groupedPaid)
        {
            var samples = kv.Value
                .OrderByDescending(x => x.DocDate)
                .ThenByDescending(x => x.DocNo)
                .ThenByDescending(x => x.Line)
                .ToList();
            var latest = samples[0];
            var totalQty = samples.Sum(x => x.StdQty);
            var totalSpend = samples.Sum(x => x.LocalSpend);
            var wAvg = totalQty > 0m
                ? decimal.Round(totalSpend / totalQty, PriceDecimals, MidpointRounding.AwayFromZero)
                : (decimal?)null;

            var agreedRow = vendorItems
                .Where(v => string.Equals(v.ICode?.Trim(), latest.ICode, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(v.Vendor?.Trim(), latest.VendorCode, StringComparison.OrdinalIgnoreCase)
                            && PoPriceNormalizationCalc.IsVendorItemActive(v.Status))
                .OrderByDescending(v => string.Equals(v.BranchCode?.Trim(), branch, StringComparison.OrdinalIgnoreCase))
                .FirstOrDefault();

            emittedVendorItems.Add((latest.ICode.ToUpperInvariant(), latest.VendorCode.ToUpperInvariant()));
            supplierProfiles.TryGetValue(latest.VendorCode, out var prof);

            rows.Add(new PoSupplierPriceBenchmarkRow
            {
                ICode = latest.ICode,
                IDesc = latest.IDesc ?? agreedRow?.IDesc,
                VendorCode = latest.VendorCode,
                VendorName = latest.VendorName ?? prof.Name,
                StdUom = latest.StdUom,
                PayTerm = prof.PayTerm,
                AgreedCurrency = agreedRow?.Currency,
                AgreedUnitPrice = agreedRow?.UnitPrice,
                AgreedPurUom = agreedRow?.PurUom,
                PriceTolerancePct = agreedRow?.PriceTolerance,
                LeadTimeDays = agreedRow?.LeadTime,
                LatestLocalStdUnitPrice = latest.LocalUnitPrice,
                LatestDocDate = latest.DocDate,
                MinLocalStdUnitPrice = samples.Min(x => x.LocalUnitPrice),
                WeightedAvgLocalStdUnitPrice = wAvg,
                MaxLocalStdUnitPrice = samples.Max(x => x.LocalUnitPrice),
                PurchasedStdQty = decimal.Round(totalQty, 4, MidpointRounding.AwayFromZero),
                TotalSpendMyr = Money(totalSpend),
                InvoiceLineCount = samples.Count
            });
        }

        // Also surface approved suppliers in PoVendorByItem that have 0 invoices in the selected period when filtered by item.
        if (itemFilter is not null)
        {
            foreach (var v in vendorItems.Where(x => PoPriceNormalizationCalc.IsVendorItemActive(x.Status)))
            {
                var vc = Normalize(v.Vendor);
                var ic = Normalize(v.ICode);
                if (vc is null || ic is null || !emittedVendorItems.Add((ic.ToUpperInvariant(), vc.ToUpperInvariant())))
                {
                    continue;
                }

                supplierProfiles.TryGetValue(vc, out var prof);
                rows.Add(new PoSupplierPriceBenchmarkRow
                {
                    ICode = ic,
                    IDesc = v.IDesc,
                    VendorCode = vc,
                    VendorName = prof.Name,
                    StdUom = Normalize(v.PurUom)?.ToUpperInvariant() ?? "—",
                    PayTerm = prof.PayTerm,
                    AgreedCurrency = v.Currency,
                    AgreedUnitPrice = v.UnitPrice,
                    AgreedPurUom = v.PurUom,
                    PriceTolerancePct = v.PriceTolerance,
                    LeadTimeDays = v.LeadTime
                });
            }
        }

        // Mark lowest weighted-average MYR supplier per (ICode, StdUom).
        var lowestByItemUom = rows
            .Where(r => r.WeightedAvgLocalStdUnitPrice is > 0m)
            .GroupBy(r => (r.ICode.ToUpperInvariant(), r.StdUom.ToUpperInvariant()))
            .ToDictionary(
                g => g.Key,
                g => g.Min(r => r.WeightedAvgLocalStdUnitPrice!.Value));

        var marked = rows
            .Select(r =>
            {
                var isLowest = r.WeightedAvgLocalStdUnitPrice is decimal avg
                    && lowestByItemUom.TryGetValue((r.ICode.ToUpperInvariant(), r.StdUom.ToUpperInvariant()), out var minAvg)
                    && avg == minAvg;
                return new PoSupplierPriceBenchmarkRow
                {
                    ICode = r.ICode,
                    IDesc = r.IDesc,
                    VendorCode = r.VendorCode,
                    VendorName = r.VendorName,
                    StdUom = r.StdUom,
                    PayTerm = r.PayTerm,
                    AgreedCurrency = r.AgreedCurrency,
                    AgreedUnitPrice = r.AgreedUnitPrice,
                    AgreedPurUom = r.AgreedPurUom,
                    PriceTolerancePct = r.PriceTolerancePct,
                    LeadTimeDays = r.LeadTimeDays,
                    LatestLocalStdUnitPrice = r.LatestLocalStdUnitPrice,
                    LatestDocDate = r.LatestDocDate,
                    MinLocalStdUnitPrice = r.MinLocalStdUnitPrice,
                    WeightedAvgLocalStdUnitPrice = r.WeightedAvgLocalStdUnitPrice,
                    MaxLocalStdUnitPrice = r.MaxLocalStdUnitPrice,
                    PurchasedStdQty = r.PurchasedStdQty,
                    TotalSpendMyr = r.TotalSpendMyr,
                    InvoiceLineCount = r.InvoiceLineCount,
                    IsLowestAvgInItem = isLowest
                };
            })
            .OrderBy(r => r.ICode, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.WeightedAvgLocalStdUnitPrice ?? decimal.MaxValue)
            .ThenBy(r => r.VendorCode, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return IvMasterOperationResult<PoInquiryPage<PoSupplierPriceBenchmarkRow>>.Ok(
            new PoInquiryPage<PoSupplierPriceBenchmarkRow>
            {
                TotalCount = marked.Count,
                Rows = marked.Skip(skip).Take(take).ToList()
            });
    }

    private async Task<IvInquiryScopeContext> GateWithViewCostAsync(
        string menuCode,
        CancellationToken cancellationToken)
    {
        var gate = await GateAsync(menuCode, cancellationToken);
        if (!gate.Succeeded)
        {
            return gate;
        }

        if (!await _accessRights.CanAsync(gate.MenuCode!, PermissionCodes.ViewCost, cancellationToken))
        {
            return IvInquiryScopeContext.Fail(
                IvMasterErrorCode.AccessDenied, "Not authorized (VIEW_COST required).");
        }

        return gate;
    }

    private static async Task<(List<PoPriceCreepRow> Rows, PoPriceCreepSummary Summary)> BuildPriceCreepRowsAsync(
        AppDbContext db,
        string company,
        string branch,
        PoInquiryQuery query,
        CancellationToken cancellationToken)
    {
        var today = (query.AsOfDate ?? DateTime.Today).Date;
        var periodFrom = (query.DateFrom ?? new DateTime(today.Year, today.Month, 1)).Date;
        var periodTo = (query.DateTo ?? today).Date;
        if (periodTo < periodFrom)
        {
            periodTo = periodFrom;
        }

        var baselineMonths = Math.Clamp(query.BaselineMonths <= 0 ? 3 : query.BaselineMonths, 1, 24);
        var baselineFrom = periodFrom.AddMonths(-baselineMonths);
        var periodToExclusive = periodTo.AddDays(1);

        var itemFilter = Normalize(query.ItemCode);
        var suppFilter = Normalize(query.SuppCode);
        var searchFilter = Normalize(query.SearchText);

        var invSlice =
            from h in db.PoInvoices.AsNoTracking()
            from l in h.Details
            where h.CompanyCode == company
                  && h.BranchCode == branch
                  && h.DeletedAtUtc == null
                  && h.Status == PoInvoiceStatuses.Posted
                  && h.Type == PoInvoiceTypes.Invoice
                  && h.DocDate >= baselineFrom
                  && h.DocDate < periodToExclusive
                  && h.CurrRate > 0m
                  && l.Qty > 0m
                  && l.ICode != null
                  && l.ICode != string.Empty
            select new
            {
                h.DocNo,
                h.DocDate,
                h.VendorCode,
                h.VendorName,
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

        if (itemFilter is not null)
        {
            invSlice = invSlice.Where(x => x.ICode == itemFilter);
        }

        if (suppFilter is not null)
        {
            invSlice = invSlice.Where(x => x.VendorCode == suppFilter);
        }

        if (searchFilter is not null)
        {
            invSlice = invSlice.Where(x =>
                x.ICode.Contains(searchFilter)
                || (x.IDesc != null && x.IDesc.Contains(searchFilter)));
        }

        var rawLines = await invSlice.ToListAsync(cancellationToken);
        if (rawLines.Count == 0)
        {
            return ([], new PoPriceCreepSummary
            {
                BaselineFrom = baselineFrom,
                BaselineTo = periodFrom.AddDays(-1)
            });
        }

        var cnLookup = await LoadLinkedCreditNotesAsync(
            db,
            company,
            branch,
            rawLines.Select(x => x.DocNo).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            cancellationToken);

        var samples = new List<NormalizedInvoiceSample>(rawLines.Count);
        foreach (var r in rawLines)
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

            samples.Add(new NormalizedInvoiceSample(
                r.ICode.Trim(),
                r.IDesc,
                r.VendorCode.Trim(),
                r.VendorName,
                stdUom.ToUpperInvariant(),
                r.DocDate.Date,
                r.DocNo,
                r.Line,
                sq,
                localSpend,
                localUnit));
        }

        var rows = new List<PoPriceCreepRow>();
        int increaseCount = 0;
        int decreaseCount = 0;
        int spike5Count = 0;
        int newBuyCount = 0;
        decimal grossIncreaseImpact = 0m;
        decimal grossSavingsImpact = 0m;

        foreach (var group in samples.GroupBy(x => (ICode: x.ICode.ToUpperInvariant(), x.StdUom)))
        {
            var currentSamples = group.Where(x => x.DocDate >= periodFrom).ToList();
            if (currentSamples.Count == 0)
            {
                continue;
            }

            var priorSamples = group.Where(x => x.DocDate < periodFrom).ToList();
            var curQty = currentSamples.Sum(x => x.StdQty);
            var curSpend = currentSamples.Sum(x => x.LocalSpend);
            if (curQty <= 0m)
            {
                continue;
            }

            var curAvg = decimal.Round(curSpend / curQty, PriceDecimals, MidpointRounding.AwayFromZero);
            var priorQty = priorSamples.Sum(x => x.StdQty);
            var priorSpend = priorSamples.Sum(x => x.LocalSpend);
            decimal? priorAvg = priorQty > 0m
                ? decimal.Round(priorSpend / priorQty, PriceDecimals, MidpointRounding.AwayFromZero)
                : null;

            decimal? delta = priorAvg is decimal pa ? decimal.Round(curAvg - pa, PriceDecimals, MidpointRounding.AwayFromZero) : null;
            decimal? changePct = PoPriceNormalizationCalc.ComputeVariancePct(curAvg, priorAvg);
            decimal? spendImpact = delta is decimal d ? Money(d * curQty) : null;

            if (priorAvg is null)
            {
                newBuyCount++;
            }
            else if (delta is decimal dl)
            {
                if (dl > 0m)
                {
                    increaseCount++;
                    if (spendImpact is decimal si && si > 0m)
                    {
                        grossIncreaseImpact += si;
                    }
                }
                else if (dl < 0m)
                {
                    decreaseCount++;
                    if (spendImpact is decimal si && si < 0m)
                    {
                        grossSavingsImpact += Math.Abs(si);
                    }
                }

                if (changePct is >= 5m)
                {
                    spike5Count++;
                }
            }

            var topSupp = currentSamples
                .GroupBy(x => x.VendorCode, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Sum(s => s.LocalSpend))
                .First();
            var latestSample = currentSamples
                .OrderByDescending(x => x.DocDate)
                .ThenByDescending(x => x.DocNo)
                .First();

            rows.Add(new PoPriceCreepRow
            {
                ICode = latestSample.ICode,
                IDesc = latestSample.IDesc,
                StdUom = group.Key.StdUom,
                PeriodStdQty = decimal.Round(curQty, 4, MidpointRounding.AwayFromZero),
                PeriodSpendMyr = Money(curSpend),
                PriorStdQty = decimal.Round(priorQty, 4, MidpointRounding.AwayFromZero),
                PriorWeightedAvgMyr = priorAvg,
                CurrentWeightedAvgMyr = curAvg,
                UnitDeltaMyr = delta,
                ChangePct = changePct,
                EstimatedSpendImpactMyr = spendImpact,
                TopSupplierCode = topSupp.Key,
                TopSupplierName = topSupp.Select(s => s.VendorName).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)),
                SupplierCount = currentSamples.Select(s => s.VendorCode).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                LatestDocDate = latestSample.DocDate
            });
        }

        var summary = new PoPriceCreepSummary
        {
            EvaluatedItemCount = rows.Count,
            PriceIncreaseCount = increaseCount,
            PriceDecreaseCount = decreaseCount,
            SpikeOver5PctCount = spike5Count,
            NewBuyCount = newBuyCount,
            GrossIncreaseImpactMyr = Money(grossIncreaseImpact),
            GrossSavingsImpactMyr = Money(grossSavingsImpact),
            NetSpendImpactMyr = Money(grossIncreaseImpact - grossSavingsImpact),
            BaselineFrom = baselineFrom,
            BaselineTo = periodFrom.AddDays(-1)
        };

        return (rows, summary);
    }

    private static IEnumerable<PoPriceCreepRow> ApplyPriceCreepPreset(
        IEnumerable<PoPriceCreepRow> rows,
        string preset)
    {
        if (string.Equals(preset, PoInquiryWorkbenchPresets.IncreasesOnly, StringComparison.OrdinalIgnoreCase))
        {
            return rows.Where(x => x.UnitDeltaMyr is > 0m);
        }

        if (string.Equals(preset, PoInquiryWorkbenchPresets.DecreasesOnly, StringComparison.OrdinalIgnoreCase))
        {
            return rows.Where(x => x.UnitDeltaMyr is < 0m);
        }

        if (string.Equals(preset, PoInquiryWorkbenchPresets.SpikeOver5Pct, StringComparison.OrdinalIgnoreCase))
        {
            return rows.Where(x => x.ChangePct is >= 5m);
        }

        if (string.Equals(preset, PoInquiryWorkbenchPresets.NewBuys, StringComparison.OrdinalIgnoreCase))
        {
            return rows.Where(x => x.PriorWeightedAvgMyr is null);
        }

        return rows;
    }

    private sealed record NormalizedInvoiceSample(
        string ICode,
        string? IDesc,
        string VendorCode,
        string? VendorName,
        string StdUom,
        DateTime DocDate,
        string DocNo,
        short Line,
        decimal StdQty,
        decimal LocalSpend,
        decimal LocalUnitPrice);
}
