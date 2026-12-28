using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Purchase;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Purchase;

/// <summary>Purchase Inquiry Phase 2 — Price History, Matching/RNI, Delivery Performance.</summary>
public sealed partial class PoPurchaseInquiryService
{
    private const int PriceDecimals = 6;

    // ============================ Purchase Price History ============================

    public async Task<IvMasterOperationResult<PoInquiryPage<PoPurchasePriceHistoryRow>>> GetPurchasePriceHistoryAsync(
        string menuCode,
        PoInquiryQuery query,
        CancellationToken cancellationToken = default)
    {
        var gate = await GateAsync(menuCode, cancellationToken);
        if (!gate.Succeeded)
        {
            return Fail<PoInquiryPage<PoPurchasePriceHistoryRow>>(gate);
        }

        var prepared = query ?? new PoInquiryQuery();
        var (skip, take) = Page(prepared);

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var company = gate.CompanyCode!;
        var branch = gate.BranchCode!;

        var slice =
            from h in db.PoInvoices.AsNoTracking()
            from l in h.Details
            where h.CompanyCode == company
                  && h.BranchCode == branch
                  && h.Status == PoInvoiceStatuses.Posted
                  && h.Type == PoInvoiceTypes.Invoice
            select new { h, l };

        slice = ApplyDate(slice, x => x.h.DocDate, prepared);
        slice = ApplyText(slice, x => x.h.VendorCode, prepared.SuppCode);
        slice = ApplyText(slice, x => x.l.ICode, prepared.ItemCode);
        slice = ApplyText(slice, x => x.h.Currency, prepared.Currency);

        var total = await slice.CountAsync(cancellationToken);
        var materialised = await slice
            .OrderByDescending(x => x.h.DocDate)
            .ThenByDescending(x => x.h.DocNo)
            .ThenByDescending(x => x.l.Line)
            .Skip(skip)
            .Take(take)
            .Select(x => new
            {
                x.h.DocDate,
                x.h.DocNo,
                x.l.Line,
                x.h.VendorCode,
                x.h.VendorName,
                x.l.ICode,
                x.l.IDesc,
                x.l.PoNo,
                x.l.PoRelNo,
                x.l.Qty,
                x.l.StdQty,
                x.l.StdCustPsize,
                x.l.StdUom,
                x.l.SellingUom,
                x.l.UnitPrice,
                x.l.Amount,
                x.l.NetAmount,
                x.l.TaxAmt,
                x.l.IsInclusive,
                x.h.Currency,
                x.h.CurrRate
            })
            .ToListAsync(cancellationToken);

        var cnLookup = await LoadLinkedCreditNotesAsync(
            db,
            company,
            branch,
            materialised.Select(m => m.DocNo).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            cancellationToken);

        var rows = materialised.Select(x =>
        {
            cnLookup.TryGetValue($"{x.DocNo.Trim().ToUpperInvariant()}|{x.Line}", out var cnAdj);
            return MapPriceHistoryRow(
                x.DocDate, x.DocNo, x.Line, x.VendorCode, x.VendorName, x.ICode, x.IDesc,
                x.PoNo, x.PoRelNo, x.Qty, x.StdQty, x.StdCustPsize, x.StdUom, x.SellingUom,
                x.UnitPrice, x.Amount, x.NetAmount, x.TaxAmt, x.IsInclusive,
                x.Currency, x.CurrRate, cnAdj.CnNet, cnAdj.CnCount > 0, prepared.NetCreditNotes);
        }).ToList();

        return IvMasterOperationResult<PoInquiryPage<PoPurchasePriceHistoryRow>>.Ok(
            new PoInquiryPage<PoPurchasePriceHistoryRow> { Rows = rows, TotalCount = total });
    }

    public async Task<IvMasterOperationResult<PoPurchasePriceHistorySummary>> GetPurchasePriceHistorySummaryAsync(
        string menuCode,
        PoInquiryQuery query,
        CancellationToken cancellationToken = default)
    {
        var gate = await GateAsync(menuCode, cancellationToken);
        if (!gate.Succeeded)
        {
            return Fail<PoPurchasePriceHistorySummary>(gate);
        }

        var prepared = query ?? new PoInquiryQuery();
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var company = gate.CompanyCode!;
        var branch = gate.BranchCode!;

        var slice =
            from h in db.PoInvoices.AsNoTracking()
            from l in h.Details
            where h.CompanyCode == company
                  && h.BranchCode == branch
                  && h.Status == PoInvoiceStatuses.Posted
                  && h.Type == PoInvoiceTypes.Invoice
                  && l.Qty != 0m
            select new { h, l };

        slice = ApplyDate(slice, x => x.h.DocDate, prepared);
        slice = ApplyText(slice, x => x.h.VendorCode, prepared.SuppCode);
        slice = ApplyText(slice, x => x.l.ICode, prepared.ItemCode);
        slice = ApplyText(slice, x => x.h.Currency, prepared.Currency);

        var ordered = await slice
            .OrderByDescending(x => x.h.DocDate)
            .ThenByDescending(x => x.h.DocNo)
            .ThenByDescending(x => x.l.Line)
            .Select(x => new
            {
                x.h.DocNo,
                x.l.Line,
                x.l.Qty,
                x.l.StdQty,
                x.l.StdCustPsize,
                x.l.SellingUom,
                x.l.StdUom,
                x.l.NetAmount,
                x.h.CurrRate
            })
            .ToListAsync(cancellationToken);

        Dictionary<string, (decimal CnNet, int CnCount)> cnLookup = new(StringComparer.OrdinalIgnoreCase);
        if (prepared.NetCreditNotes && ordered.Count > 0)
        {
            cnLookup = await LoadLinkedCreditNotesAsync(
                db,
                company,
                branch,
                ordered.Select(x => x.DocNo).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                cancellationToken);
        }

        var prices = new List<decimal>(ordered.Count);
        var localStdSamples = new List<(string StdUom, decimal StdQty, decimal LocalAmount, decimal LocalUnit)>();

        foreach (var row in ordered)
        {
            decimal effectiveNet = row.NetAmount;
            if (prepared.NetCreditNotes
                && cnLookup.TryGetValue($"{row.DocNo.Trim().ToUpperInvariant()}|{row.Line}", out var cn))
            {
                effectiveNet = Math.Max(0m, row.NetAmount - cn.CnNet);
            }

            prices.Add(effectiveNet / row.Qty);

            var effStdQty = PoPriceNormalizationCalc.ResolveEffectiveStdQty(
                row.Qty, row.StdQty, row.StdCustPsize, row.SellingUom, row.StdUom);
            var resolvedStdUom = !string.IsNullOrWhiteSpace(row.StdUom)
                ? row.StdUom!.Trim()
                : (!string.IsNullOrWhiteSpace(row.SellingUom) ? row.SellingUom!.Trim() : null);
            var localStdUnit = PoPriceNormalizationCalc.ComputeLocalUnitPrice(effectiveNet, row.CurrRate, effStdQty);
            if (resolvedStdUom is not null && effStdQty is > 0m && row.CurrRate > 0m && localStdUnit is decimal lu)
            {
                localStdSamples.Add((resolvedStdUom, effStdQty.Value, effectiveNet * row.CurrRate, lu));
            }
        }

        string? uniformStdUom = null;
        decimal? latestLocal = null;
        decimal? prevLocal = null;
        decimal? minLocal = null;
        decimal? maxLocal = null;
        decimal? weightedAvgLocal = null;
        decimal? vsPrevPct = null;

        var distinctStdUoms = localStdSamples
            .Select(s => s.StdUom)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (distinctStdUoms.Count == 1 && localStdSamples.Count > 0)
        {
            uniformStdUom = distinctStdUoms[0].ToUpperInvariant();
            latestLocal = localStdSamples[0].LocalUnit;
            prevLocal = localStdSamples.Count > 1 ? localStdSamples[1].LocalUnit : null;
            minLocal = localStdSamples.Min(x => x.LocalUnit);
            maxLocal = localStdSamples.Max(x => x.LocalUnit);
            var totalStdQty = localStdSamples.Sum(x => x.StdQty);
            var totalLocalAmt = localStdSamples.Sum(x => x.LocalAmount);
            weightedAvgLocal = totalStdQty > 0m
                ? decimal.Round(totalLocalAmt / totalStdQty, PriceDecimals, MidpointRounding.AwayFromZero)
                : null;
            vsPrevPct = PoPriceNormalizationCalc.ComputeVariancePct(latestLocal, prevLocal);
        }

        var summary = new PoPurchasePriceHistorySummary
        {
            SampleCount = prices.Count,
            LatestNetUnitPrice = prices.Count > 0 ? prices[0] : null,
            PreviousNetUnitPrice = prices.Count > 1 ? prices[1] : null,
            MinNetUnitPrice = prices.Count > 0 ? prices.Min() : null,
            MaxNetUnitPrice = prices.Count > 0 ? prices.Max() : null,
            AvgNetUnitPrice = prices.Count > 0 ? prices.Average() : null,
            NormalizedStdUom = uniformStdUom,
            LatestLocalStdUnitPrice = latestLocal,
            PreviousLocalStdUnitPrice = prevLocal,
            MinLocalStdUnitPrice = minLocal,
            MaxLocalStdUnitPrice = maxLocal,
            WeightedAvgLocalStdUnitPrice = weightedAvgLocal,
            LatestVsPreviousLocalPct = vsPrevPct
        };

        return IvMasterOperationResult<PoPurchasePriceHistorySummary>.Ok(summary);
    }

    public async Task<IvMasterOperationResult<IReadOnlyList<PoPurchasePriceTrendPoint>>> GetPurchasePriceTrendAsync(
        string menuCode,
        PoInquiryQuery query,
        CancellationToken cancellationToken = default)
    {
        var gate = await GateAsync(menuCode, cancellationToken);
        if (!gate.Succeeded)
        {
            return Fail<IReadOnlyList<PoPurchasePriceTrendPoint>>(gate);
        }

        var prepared = query ?? new PoInquiryQuery();
        var itemCode = Normalize(prepared.ItemCode);
        if (itemCode is null)
        {
            return IvMasterOperationResult<IReadOnlyList<PoPurchasePriceTrendPoint>>.Ok([]);
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var company = gate.CompanyCode!;
        var branch = gate.BranchCode!;

        var slice =
            from h in db.PoInvoices.AsNoTracking()
            from l in h.Details
            where h.CompanyCode == company
                  && h.BranchCode == branch
                  && h.Status == PoInvoiceStatuses.Posted
                  && h.Type == PoInvoiceTypes.Invoice
                  && l.ICode == itemCode
                  && l.Qty > 0m
                  && h.CurrRate > 0m
            select new { h, l };

        slice = ApplyDate(slice, x => x.h.DocDate, prepared);
        slice = ApplyText(slice, x => x.h.VendorCode, prepared.SuppCode);
        slice = ApplyText(slice, x => x.h.Currency, prepared.Currency);

        var raw = await slice
            .OrderByDescending(x => x.h.DocDate)
            .ThenByDescending(x => x.h.DocNo)
            .ThenByDescending(x => x.l.Line)
            .Take(500)
            .Select(x => new
            {
                x.h.DocDate,
                x.h.DocNo,
                x.l.Line,
                x.h.VendorCode,
                x.h.VendorName,
                x.h.Currency,
                x.h.CurrRate,
                x.l.Qty,
                x.l.StdQty,
                x.l.StdCustPsize,
                x.l.SellingUom,
                x.l.StdUom,
                x.l.NetAmount
            })
            .ToListAsync(cancellationToken);

        Dictionary<string, (decimal CnNet, int CnCount)> cnLookup = new(StringComparer.OrdinalIgnoreCase);
        if (prepared.NetCreditNotes && raw.Count > 0)
        {
            cnLookup = await LoadLinkedCreditNotesAsync(
                db,
                company,
                branch,
                raw.Select(x => x.DocNo).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                cancellationToken);
        }

        var points = new List<PoPurchasePriceTrendPoint>();
        foreach (var r in raw.OrderBy(x => x.DocDate).ThenBy(x => x.DocNo).ThenBy(x => x.Line))
        {
            var effectiveNet = r.NetAmount;
            if (prepared.NetCreditNotes
                && cnLookup.TryGetValue($"{r.DocNo.Trim().ToUpperInvariant()}|{r.Line}", out var cn))
            {
                effectiveNet = Math.Max(0m, r.NetAmount - cn.CnNet);
            }

            var effStdQty = PoPriceNormalizationCalc.ResolveEffectiveStdQty(
                r.Qty, r.StdQty, r.StdCustPsize, r.SellingUom, r.StdUom);
            var localUnit = PoPriceNormalizationCalc.ComputeLocalUnitPrice(effectiveNet, r.CurrRate, effStdQty);
            if (localUnit is not decimal lu || lu <= 0m)
            {
                continue;
            }

            points.Add(new PoPurchasePriceTrendPoint
            {
                DocDate = r.DocDate.Date,
                DocNo = r.DocNo,
                VendorCode = string.IsNullOrWhiteSpace(r.VendorCode) ? "UNKNOWN" : r.VendorCode.Trim(),
                VendorName = r.VendorName,
                StdUom = !string.IsNullOrWhiteSpace(r.StdUom) ? r.StdUom : r.SellingUom,
                Currency = r.Currency,
                NetStdUnitPrice = PoPriceNormalizationCalc.ComputeUnitPrice(effectiveNet, effStdQty),
                LocalNetStdUnitPrice = lu
            });
        }

        return IvMasterOperationResult<IReadOnlyList<PoPurchasePriceTrendPoint>>.Ok(points);
    }

    private static async Task<Dictionary<string, (decimal CnNet, int CnCount)>> LoadLinkedCreditNotesAsync(
        AppDbContext db,
        string company,
        string branch,
        string[] invoiceDocNos,
        CancellationToken cancellationToken)
    {
        if (invoiceDocNos.Length == 0)
        {
            return new Dictionary<string, (decimal, int)>(StringComparer.OrdinalIgnoreCase);
        }

        var cnLines = await (
            from h in db.PoInvoices.AsNoTracking()
            from l in h.Details
            where h.CompanyCode == company
                  && h.BranchCode == branch
                  && h.Status == PoInvoiceStatuses.Posted
                  && h.Type == PoInvoiceTypes.CreditNote
                  && h.InvNo != null
                  && invoiceDocNos.Contains(h.InvNo)
                  && l.ReferencedInvoiceLineNo != null
            select new
            {
                h.InvNo,
                RefLine = l.ReferencedInvoiceLineNo!.Value,
                l.NetAmount
            })
            .ToListAsync(cancellationToken);

        return cnLines
            .GroupBy(x => $"{x.InvNo!.Trim().ToUpperInvariant()}|{x.RefLine}", StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => (g.Sum(c => Math.Abs(c.NetAmount)), g.Count()),
                StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// ItemDiscAmount = Amount − PostDiscountBase where
    /// PostDiscountBase = IsInclusive ? NetAmount+TaxAmt : NetAmount.
    /// </summary>
    internal static decimal ComputeItemDiscAmount(
        decimal amount,
        decimal netAmount,
        decimal taxAmt,
        bool isInclusive) =>
        PoOrderCalc.RoundMoney(
            amount - (isInclusive
                ? PoOrderCalc.RoundMoney(netAmount + taxAmt)
                : PoOrderCalc.RoundMoney(netAmount)));

    internal static decimal? ComputeLocalAmount(decimal netAmount, decimal currRate) =>
        currRate > 0m ? PoOrderCalc.RoundMoney(netAmount * currRate) : null;

    private static PoPurchasePriceHistoryRow MapPriceHistoryRow(
        DateTime docDate,
        string docNo,
        short line,
        string? vendorCode,
        string? vendorName,
        string? iCode,
        string? iDesc,
        string? poNo,
        short? poRelNo,
        decimal qty,
        decimal stdQty,
        decimal stdCustPsize,
        string? stdUom,
        string? sellingUom,
        decimal unitPrice,
        decimal amount,
        decimal netAmount,
        decimal taxAmt,
        bool isInclusive,
        string? currency,
        decimal currRate,
        decimal cnNetAdjustment,
        bool hasCn,
        bool netCreditNotes)
    {
        var effectiveNet = netCreditNotes ? Math.Max(0m, netAmount - cnNetAdjustment) : netAmount;
        var resolvedStdUom = !string.IsNullOrWhiteSpace(stdUom) ? stdUom : sellingUom;
        var resolvedUom = !string.IsNullOrWhiteSpace(sellingUom) ? sellingUom : stdUom;
        var effStdQty = PoPriceNormalizationCalc.ResolveEffectiveStdQty(qty, stdQty, stdCustPsize, sellingUom, stdUom);

        return new PoPurchasePriceHistoryRow
        {
            DocDate = docDate,
            DocNo = docNo,
            Line = line,
            VendorCode = vendorCode,
            VendorName = vendorName,
            ICode = iCode,
            IDesc = iDesc,
            PoNo = poNo,
            PoRelNo = poRelNo,
            Qty = qty,
            Uom = !string.IsNullOrWhiteSpace(stdUom) ? stdUom : sellingUom,
            EffectiveStdQty = effStdQty,
            StdUom = resolvedStdUom,
            UnitPrice = unitPrice,
            ItemDiscAmount = ComputeItemDiscAmount(amount, netAmount, taxAmt, isInclusive),
            NetAmount = effectiveNet,
            CreditNoteAdjustment = cnNetAdjustment,
            HasCreditNote = hasCn,
            NetUnitPrice = qty != 0m ? effectiveNet / qty : null,
            NetStdUnitPrice = PoPriceNormalizationCalc.ComputeUnitPrice(effectiveNet, effStdQty),
            Currency = currency,
            CurrRate = currRate,
            LocalAmount = ComputeLocalAmount(effectiveNet, currRate),
            LocalNetStdUnitPrice = PoPriceNormalizationCalc.ComputeLocalUnitPrice(effectiveNet, currRate, effStdQty)
        };
    }

    // ============================ PO Matching ============================

    public async Task<IvMasterOperationResult<PoInquiryPage<PoMatchingRow>>> GetPoMatchingAsync(
        string menuCode,
        PoInquiryQuery query,
        CancellationToken cancellationToken = default)
    {
        var gate = await GateAsync(menuCode, cancellationToken);
        if (!gate.Succeeded)
        {
            return Fail<PoInquiryPage<PoMatchingRow>>(gate);
        }

        var prepared = query ?? new PoInquiryQuery();
        var (skip, take) = Page(prepared);

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var company = gate.CompanyCode!;
        var branch = gate.BranchCode!;

        var spine = await BuildMatchingSpineAsync(db, company, branch, prepared, cancellationToken);
        var preset = Normalize(prepared.WorkbenchPreset)
                     ?? PoInquiryWorkbenchPresets.ReceivedNotInvoiced;

        // Qty-only presets: filter spine first, then aggregate invoice/GR for the page.
        // Status presets that need invoice data: map all, filter by MatchingStatus, then page.
        var needsFullMap = string.Equals(preset, PoInquiryWorkbenchPresets.FullyMatched, StringComparison.OrdinalIgnoreCase)
            || string.Equals(preset, PoInquiryWorkbenchPresets.PriceMismatch, StringComparison.OrdinalIgnoreCase)
            || string.Equals(preset, PoInquiryWorkbenchPresets.All, StringComparison.OrdinalIgnoreCase);

        List<PoMatchingRow> rows;
        int total;

        if (needsFullMap)
        {
            var keys = spine.Select(x => (x.PoNo, x.PoRelNo, x.Line)).ToList();
            var invAggs = await LoadInvoiceAggregatesAsync(db, company, branch, keys, cancellationToken);
            var grAggs = await LoadGrAggregatesAsync(db, company, branch, keys, cancellationToken);
            var vendorTols = await LoadVendorPriceTolerancesAsync(db, company, branch, spine, cancellationToken);
            var mapped = spine.Select(s =>
            {
                invAggs.TryGetValue((s.PoNo, s.PoRelNo, s.Line), out var inv);
                grAggs.TryGetValue((s.PoNo, s.PoRelNo, s.Line), out var gr);
                vendorTols.TryGetValue((NormalizeKey(s.VendCode), NormalizeKey(s.ICode)), out var vendorTol);
                return MapMatchingRow(s, inv, gr, vendorTol);
            }).ToList();

            if (string.Equals(preset, PoInquiryWorkbenchPresets.FullyMatched, StringComparison.OrdinalIgnoreCase))
            {
                mapped = mapped.Where(x => x.MatchingStatus == PoMatchingStatuses.FullyMatched).ToList();
            }
            else if (string.Equals(preset, PoInquiryWorkbenchPresets.PriceMismatch, StringComparison.OrdinalIgnoreCase))
            {
                mapped = mapped.Where(x => x.MatchingStatus == PoMatchingStatuses.PriceMismatch).ToList();
            }

            total = mapped.Count;
            rows = mapped
                .OrderByDescending(x => x.PoDate)
                .ThenByDescending(x => x.PoNo)
                .ThenBy(x => x.Line)
                .Skip(skip)
                .Take(take)
                .ToList();
        }
        else
        {
            var filtered = ApplyMatchingQtyPreset(spine, preset);
            total = filtered.Count;
            var page = filtered
                .OrderByDescending(x => x.PoDate)
                .ThenByDescending(x => x.PoNo)
                .ThenBy(x => x.Line)
                .Skip(skip)
                .Take(take)
                .ToList();

            if (page.Count == 0)
            {
                rows = [];
            }
            else
            {
                var keys = page.Select(x => (x.PoNo, x.PoRelNo, x.Line)).ToList();
                var invAggs = await LoadInvoiceAggregatesAsync(db, company, branch, keys, cancellationToken);
                var grAggs = await LoadGrAggregatesAsync(db, company, branch, keys, cancellationToken);
                var vendorTols = await LoadVendorPriceTolerancesAsync(db, company, branch, page, cancellationToken);
                rows = page.Select(spineRow =>
                {
                    invAggs.TryGetValue((spineRow.PoNo, spineRow.PoRelNo, spineRow.Line), out var inv);
                    grAggs.TryGetValue((spineRow.PoNo, spineRow.PoRelNo, spineRow.Line), out var gr);
                    vendorTols.TryGetValue(
                        (NormalizeKey(spineRow.VendCode), NormalizeKey(spineRow.ICode)),
                        out var vendorTol);
                    return MapMatchingRow(spineRow, inv, gr, vendorTol);
                }).ToList();
            }
        }

        return IvMasterOperationResult<PoInquiryPage<PoMatchingRow>>.Ok(
            new PoInquiryPage<PoMatchingRow> { Rows = rows, TotalCount = total });
    }

    public async Task<IvMasterOperationResult<PoMatchingSummary>> GetPoMatchingSummaryAsync(
        string menuCode,
        PoInquiryQuery query,
        CancellationToken cancellationToken = default)
    {
        var gate = await GateAsync(menuCode, cancellationToken);
        if (!gate.Succeeded)
        {
            return Fail<PoMatchingSummary>(gate);
        }

        var prepared = query ?? new PoInquiryQuery();
        prepared.WorkbenchPreset = null;

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var company = gate.CompanyCode!;
        var branch = gate.BranchCode!;

        var spine = await BuildMatchingSpineAsync(db, company, branch, prepared, cancellationToken);
        // Summary status counts need invoice aggregates for PRICE_MISMATCH — load for all spine rows.
        // Cap via paging is not applied to summary chips (same as Outstanding).
        var keys = spine.Select(x => (x.PoNo, x.PoRelNo, x.Line)).ToList();
        var invAggs = keys.Count == 0
            ? new Dictionary<(string, short, short), InvoiceAgg>()
            : await LoadInvoiceAggregatesAsync(db, company, branch, keys, cancellationToken);
        var vendorTols = await LoadVendorPriceTolerancesAsync(db, company, branch, spine, cancellationToken);

        var summary = new PoMatchingSummary();
        foreach (var s in spine)
        {
            invAggs.TryGetValue((s.PoNo, s.PoRelNo, s.Line), out var inv);
            vendorTols.TryGetValue((NormalizeKey(s.VendCode), NormalizeKey(s.ICode)), out var vendorTol);
            var row = MapMatchingRow(s, inv, null, vendorTol);
            switch (row.MatchingStatus)
            {
                case PoMatchingStatuses.ReceivedNotInvoiced:
                    summary.ReceivedNotInvoicedCount++;
                    break;
                case PoMatchingStatuses.PoOutstanding:
                    summary.PoOutstandingCount++;
                    break;
                case PoMatchingStatuses.PartiallyMatched:
                    summary.PartiallyMatchedCount++;
                    break;
                case PoMatchingStatuses.FullyMatched:
                    summary.FullyMatchedCount++;
                    break;
                case PoMatchingStatuses.PriceMismatch:
                    summary.PriceMismatchCount++;
                    break;
                case PoMatchingStatuses.InvoicedNotReceived:
                    summary.InvoicedNotReceivedCount++;
                    break;
            }
        }

        return IvMasterOperationResult<PoMatchingSummary>.Ok(summary);
    }

    private sealed class MatchingSpineRow
    {
        public string PoNo { get; init; } = string.Empty;
        public short PoRelNo { get; init; }
        public DateTime? PoDate { get; init; }
        public string? VendCode { get; init; }
        public string? VendName { get; init; }
        public string? Buyer { get; init; }
        public string? CurCode { get; init; }
        public short Line { get; init; }
        public string? ICode { get; init; }
        public string? IDesc { get; init; }
        public string? PurchaseUom { get; init; }
        public decimal PoUnitPrice { get; init; }
        public decimal PoPurQty { get; init; }
        public decimal RecvQty { get; init; }
        public decimal ReturnQty { get; init; }
        public decimal InvoicedQty { get; init; }
        public decimal BalanceQty { get; init; }
        public decimal NetAmount { get; init; }
        public DateTime? EtaDate { get; init; }
        public string? ToWarehouse { get; init; }
        public decimal? InvoicePriceTolerance { get; set; }
    }

    private sealed class InvoiceAgg
    {
        public decimal InvoiceAmount { get; init; }
        public decimal InvoiceQtyPosted { get; init; }
        public int DistinctDocCount { get; init; }
        public bool HasMultipleInvoicePrices { get; init; }
        public string? LatestInvoiceDocNo { get; init; }
        public string? LatestInvoiceCurrency { get; init; }
        public decimal? LatestInvoicePriceTolerance { get; init; }
    }

    private sealed class GrAgg
    {
        public int DistinctBatchCount { get; init; }
        public int? SingleBatchNo { get; init; }
    }

    private async Task<List<MatchingSpineRow>> BuildMatchingSpineAsync(
        AppDbContext db,
        string company,
        string branch,
        PoInquiryQuery prepared,
        CancellationToken cancellationToken)
    {
        var maxRel =
            from o in db.PoOrders.AsNoTracking()
            where o.CompanyCode == company && o.BranchCode == branch
            group o by o.PoNo into g
            select new { PoNo = g.Key, MaxRel = g.Max(x => x.PoRelNo) };

        var query =
            from h in db.PoOrders.AsNoTracking()
            join m in maxRel
                on new { h.PoNo, h.PoRelNo } equals new { m.PoNo, PoRelNo = m.MaxRel }
            from line in h.Details
            where h.CompanyCode == company
                  && h.BranchCode == branch
                  && h.Status != PoOrderStatuses.Cancelled
            select new { h, line };

        query = ApplyNullableDate(query, x => x.h.PoDate, prepared);
        query = ApplyText(query, x => x.h.VendCode, prepared.SuppCode);
        query = ApplyText(query, x => x.h.Buyer, prepared.BuyerCode);
        query = ApplyText(query, x => x.line.ICode, prepared.ItemCode);
        query = ApplyText(query, x => x.line.ToWarehouse, prepared.Warehouse);

        var rows = await query
            .Select(x => new MatchingSpineRow
            {
                PoNo = x.h.PoNo,
                PoRelNo = x.h.PoRelNo,
                PoDate = x.h.PoDate,
                VendCode = x.h.VendCode,
                VendName = x.h.VendName,
                Buyer = x.h.Buyer,
                CurCode = x.h.CurCode,
                Line = x.line.Line,
                ICode = x.line.ICode,
                IDesc = x.line.IDesc,
                PurchaseUom = x.line.PurchaseUom,
                PoUnitPrice = x.line.PoUnitPrice,
                PoPurQty = x.line.PoPurQty,
                RecvQty = x.line.RecvQty,
                ReturnQty = x.line.ReturnQty,
                InvoicedQty = x.line.InvoicedQty,
                BalanceQty = x.line.BalanceQty,
                NetAmount = x.line.NetAmount,
                EtaDate = x.line.EtaDate,
                ToWarehouse = x.line.ToWarehouse
            })
            .ToListAsync(cancellationToken);

        return rows;
    }

    private static List<MatchingSpineRow> ApplyMatchingQtyPreset(
        List<MatchingSpineRow> spine,
        string preset)
    {
        if (string.Equals(preset, PoInquiryWorkbenchPresets.ReceivedNotInvoiced, StringComparison.OrdinalIgnoreCase))
        {
            return spine.Where(x =>
                PoOrderCalc.ComputeInvoiceable(x.RecvQty, x.ReturnQty, x.InvoicedQty) > 0m).ToList();
        }

        if (string.Equals(preset, PoInquiryWorkbenchPresets.PoOutstanding, StringComparison.OrdinalIgnoreCase))
        {
            return spine.Where(x => x.BalanceQty > 0m && x.RecvQty == 0m).ToList();
        }

        if (string.Equals(preset, PoInquiryWorkbenchPresets.PartiallyMatched, StringComparison.OrdinalIgnoreCase))
        {
            return spine.Where(x => x.BalanceQty > 0m && x.RecvQty > 0m).ToList();
        }

        if (string.Equals(preset, PoInquiryWorkbenchPresets.InvoicedNotReceived, StringComparison.OrdinalIgnoreCase))
        {
            return spine.Where(x =>
                PoOrderCalc.ComputeOverInvoiced(x.RecvQty, x.ReturnQty, x.InvoicedQty) > 0m).ToList();
        }

        return spine;
    }

    private async Task<Dictionary<(string PoNo, short Rel, short Line), InvoiceAgg>> LoadInvoiceAggregatesAsync(
        AppDbContext db,
        string company,
        string branch,
        List<(string PoNo, short Rel, short Line)> keys,
        CancellationToken cancellationToken)
    {
        if (keys.Count == 0)
        {
            return new Dictionary<(string, short, short), InvoiceAgg>();
        }

        var poNos = keys.Select(x => x.PoNo).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        var lines = await (
            from d in db.PoInvoiceDetails.AsNoTracking()
            join h in db.PoInvoices.AsNoTracking()
                on new { d.CompanyCode, d.BranchCode, d.DocNo }
                equals new { h.CompanyCode, h.BranchCode, h.DocNo }
            where d.CompanyCode == company
                  && d.BranchCode == branch
                  && h.Status == PoInvoiceStatuses.Posted
                  && h.Type == PoInvoiceTypes.Invoice
                  && d.PoNo != null
                  && poNos.Contains(d.PoNo)
            select new
            {
                PoNo = d.PoNo!,
                Rel = d.PoRelNo ?? (short)0,
                Line = d.PoLineNo ?? (short)0,
                d.Qty,
                d.NetAmount,
                d.UnitPrice,
                h.DocNo,
                h.DocDate,
                h.Currency,
                h.PriceTolerance
            }).ToListAsync(cancellationToken);

        var keySet = keys.ToHashSet();
        return lines
            .Where(x => keySet.Contains((x.PoNo, x.Rel, x.Line)))
            .GroupBy(x => (x.PoNo, x.Rel, x.Line))
            .ToDictionary(
                g => g.Key,
                g =>
                {
                    var list = g.ToList();
                    var roundedPrices = list
                        .Select(x => PoOrderCalc.RoundPrice(x.UnitPrice, PriceDecimals))
                        .Distinct()
                        .ToList();
                    var latest = list
                        .OrderByDescending(x => x.DocDate)
                        .ThenByDescending(x => x.DocNo)
                        .First();
                    return new InvoiceAgg
                    {
                        InvoiceAmount = list.Sum(x => x.NetAmount),
                        InvoiceQtyPosted = list.Sum(x => x.Qty),
                        DistinctDocCount = list.Select(x => x.DocNo).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                        HasMultipleInvoicePrices = roundedPrices.Count >= 2,
                        LatestInvoiceDocNo = latest.DocNo,
                        LatestInvoiceCurrency = latest.Currency,
                        LatestInvoicePriceTolerance = latest.PriceTolerance
                    };
                });
    }

    private async Task<Dictionary<(string PoNo, short Rel, short Line), GrAgg>> LoadGrAggregatesAsync(
        AppDbContext db,
        string company,
        string branch,
        List<(string PoNo, short Rel, short Line)> keys,
        CancellationToken cancellationToken)
    {
        if (keys.Count == 0)
        {
            return new Dictionary<(string, short, short), GrAgg>();
        }

        var poNos = keys.Select(x => x.PoNo).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        var lines = await (
            from d in db.IvTrxBatchDetails.AsNoTracking()
            join b in db.IvTrxBatches.AsNoTracking() on d.BatchId equals b.Id
            where d.CompanyCode == company
                  && d.BranchCode == branch
                  && GoodsReceiptTrxTypes.Contains(d.TrxType)
                  && d.PoNo != null
                  && poNos.Contains(d.PoNo)
            select new
            {
                PoNo = d.PoNo!,
                Rel = d.PoRelNo ?? (short)0,
                Line = d.PoLineNo ?? (short)0,
                b.BatchNo
            }).ToListAsync(cancellationToken);

        var keySet = keys.ToHashSet();
        return lines
            .Where(x => keySet.Contains((x.PoNo, x.Rel, x.Line)))
            .GroupBy(x => (x.PoNo, x.Rel, x.Line))
            .ToDictionary(
                g => g.Key,
                g =>
                {
                    var batches = g.Select(x => x.BatchNo).Distinct().ToList();
                    return new GrAgg
                    {
                        DistinctBatchCount = batches.Count,
                        SingleBatchNo = batches.Count == 1 ? batches[0] : null
                    };
                });
    }

    private static async Task<Dictionary<(string Vendor, string ICode), decimal>> LoadVendorPriceTolerancesAsync(
        AppDbContext db,
        string company,
        string branch,
        List<MatchingSpineRow> page,
        CancellationToken cancellationToken)
    {
        var pairs = page
            .Select(x => (Vendor: NormalizeKey(x.VendCode), ICode: NormalizeKey(x.ICode)))
            .Where(x => x.Vendor.Length > 0 && x.ICode.Length > 0)
            .Distinct()
            .ToList();

        if (pairs.Count == 0)
        {
            return new Dictionary<(string, string), decimal>();
        }

        var vendors = pairs.Select(x => x.Vendor).Distinct().ToList();
        var items = pairs.Select(x => x.ICode).Distinct().ToList();

        var rows = await db.PoVendorByItems.AsNoTracking()
            .Where(x => x.CompanyCode == company
                        && x.Vendor != null
                        && x.ICode != null
                        && vendors.Contains(x.Vendor)
                        && items.Contains(x.ICode)
                        && (x.BranchCode == branch || x.BranchCode == null || x.BranchCode == string.Empty))
            .Select(x => new { x.Vendor, x.ICode, x.BranchCode, x.PriceTolerance, x.PurUom })
            .ToListAsync(cancellationToken);

        var result = new Dictionary<(string, string), decimal>();
        foreach (var pair in pairs)
        {
            var spine = page.First(x =>
                NormalizeKey(x.VendCode) == pair.Vendor && NormalizeKey(x.ICode) == pair.ICode);
            var purUom = (spine.PurchaseUom ?? string.Empty).Trim();
            var match = rows
                .Where(x => string.Equals(x.Vendor, pair.Vendor, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(x.ICode, pair.ICode, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(x => string.Equals(x.BranchCode, branch, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(x => purUom.Length > 0
                    && string.Equals(x.PurUom, purUom, StringComparison.OrdinalIgnoreCase))
                .FirstOrDefault();
            result[pair] = match?.PriceTolerance is decimal t
                ? (t < 0m ? 0m : (t > 100m ? 100m : t))
                : 0m;
        }

        return result;
    }

    private static PoMatchingRow MapMatchingRow(
        MatchingSpineRow spine,
        InvoiceAgg? inv,
        GrAgg? gr,
        decimal vendorTol)
    {
        var netReceived = PoOrderCalc.ComputeNetReceived(spine.RecvQty, spine.ReturnQty);
        var invoiceable = PoOrderCalc.ComputeInvoiceable(spine.RecvQty, spine.ReturnQty, spine.InvoicedQty);
        var overInvoiced = PoOrderCalc.ComputeOverInvoiced(spine.RecvQty, spine.ReturnQty, spine.InvoicedQty);
        var receivedAmount = spine.PoPurQty > 0m
            ? PoOrderCalc.RoundMoney(spine.NetAmount * netReceived / spine.PoPurQty)
            : 0m;

        decimal? effectivePrice = null;
        if (inv is { InvoiceQtyPosted: not 0m })
        {
            effectivePrice = inv.InvoiceAmount / inv.InvoiceQtyPosted;
        }

        var currencyOk = CurrenciesEqual(spine.CurCode, inv?.LatestInvoiceCurrency);
        var canCompare = currencyOk && effectivePrice is not null;
        var effectiveTol = PoToleranceLookup.EffectivePriceTolerance(
            inv?.LatestInvoicePriceTolerance, vendorTol);

        var priceMismatch = false;
        decimal? priceVariance = null;
        decimal? priceVariancePct = null;
        if (canCompare)
        {
            priceMismatch = !PoOrderCalc.ValidatePriceTolerance(
                spine.PoUnitPrice,
                effectivePrice!.Value,
                effectiveTol,
                PriceDecimals,
                out _);
            priceVariance = PoOrderCalc.RoundPrice(effectivePrice.Value - spine.PoUnitPrice, PriceDecimals);
            if (spine.PoUnitPrice != 0m)
            {
                priceVariancePct = Math.Abs(effectivePrice.Value - spine.PoUnitPrice) / spine.PoUnitPrice * 100m;
            }
        }

        var status = ResolveMatchingStatus(
            overInvoiced, priceMismatch && canCompare, invoiceable, spine.BalanceQty, spine.RecvQty, spine.PoPurQty);

        return new PoMatchingRow
        {
            PoNo = spine.PoNo,
            PoRelNo = spine.PoRelNo,
            PoDate = spine.PoDate,
            VendCode = spine.VendCode,
            VendName = spine.VendName,
            Buyer = spine.Buyer,
            CurCode = spine.CurCode,
            Line = spine.Line,
            ICode = spine.ICode,
            IDesc = spine.IDesc,
            PurchaseUom = spine.PurchaseUom,
            PoUnitPrice = spine.PoUnitPrice,
            PoPurQty = spine.PoPurQty,
            RecvQty = spine.RecvQty,
            ReturnQty = spine.ReturnQty,
            NetReceivedQty = netReceived,
            InvoicedQty = spine.InvoicedQty,
            InvoiceableQty = invoiceable,
            OverInvoicedQty = overInvoiced,
            BalanceQty = spine.BalanceQty,
            PoAmount = spine.NetAmount,
            ReceivedAmount = receivedAmount,
            InvoiceAmount = inv?.InvoiceAmount ?? 0m,
            InvoiceQtyPosted = inv?.InvoiceQtyPosted ?? 0m,
            EffectiveInvoiceUnitPrice = effectivePrice,
            QtyVariance = netReceived - spine.InvoicedQty,
            PriceVariance = priceVariance,
            PriceVariancePct = priceVariancePct,
            MatchingStatus = status,
            PriceMismatch = priceMismatch,
            OverInvoiced = overInvoiced > 0m,
            HasMultipleInvoices = (inv?.DistinctDocCount ?? 0) > 1,
            HasMultipleInvoicePrices = inv?.HasMultipleInvoicePrices ?? false,
            HasMultipleGRs = (gr?.DistinctBatchCount ?? 0) > 1,
            LatestInvoiceDocNo = inv?.LatestInvoiceDocNo,
            SingleGrBatchNo = gr?.SingleBatchNo,
            EtaDate = spine.EtaDate,
            ToWarehouse = spine.ToWarehouse
        };
    }

    internal static string ResolveMatchingStatus(
        decimal overInvoicedQty,
        bool priceMismatch,
        decimal invoiceableQty,
        decimal balanceQty,
        decimal recvQty,
        decimal poPurQty)
    {
        if (overInvoicedQty > 0m)
        {
            return PoMatchingStatuses.InvoicedNotReceived;
        }

        if (priceMismatch)
        {
            return PoMatchingStatuses.PriceMismatch;
        }

        if (invoiceableQty > 0m)
        {
            return PoMatchingStatuses.ReceivedNotInvoiced;
        }

        if (balanceQty > 0m && recvQty == 0m)
        {
            return PoMatchingStatuses.PoOutstanding;
        }

        if (balanceQty > 0m && recvQty > 0m)
        {
            return PoMatchingStatuses.PartiallyMatched;
        }

        if (balanceQty == 0m && invoiceableQty == 0m && overInvoicedQty == 0m)
        {
            return PoMatchingStatuses.FullyMatched;
        }

        if (poPurQty <= 0m)
        {
            return PoMatchingStatuses.Exception;
        }

        return PoMatchingStatuses.Exception;
    }

    private static bool CurrenciesEqual(string? a, string? b)
    {
        var left = (a ?? string.Empty).Trim();
        var right = (b ?? string.Empty).Trim();
        return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeKey(string? value) => (value ?? string.Empty).Trim();

    // ============================ Delivery Performance ============================

    public Task<IvMasterOperationResult<PoInquiryPage<PoDeliveryPerformanceRow>>> GetSupplierDeliveryPerformanceAsync(
        string menuCode,
        PoInquiryQuery query,
        CancellationToken cancellationToken = default) =>
        GetDeliveryPerformanceSummaryAsync(menuCode, query, cancellationToken);

    public async Task<IvMasterOperationResult<PoInquiryPage<PoDeliveryPerformanceLineRow>>> GetDeliveryPerformanceLinesAsync(
        string menuCode,
        PoInquiryQuery query,
        CancellationToken cancellationToken = default)
    {
        var gate = await GateAsync(menuCode, cancellationToken);
        if (!gate.Succeeded)
        {
            return Fail<PoInquiryPage<PoDeliveryPerformanceLineRow>>(gate);
        }

        var prepared = query ?? new PoInquiryQuery();
        var (skip, take) = Page(prepared);
        var asOf = prepared.AsOfDate?.Date ?? DateTime.Today;

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var company = gate.CompanyCode!;
        var branch = gate.BranchCode!;

        var lines = await LoadDeliveryPerformanceLinesAsync(db, company, branch, prepared, asOf, cancellationToken);
        var total = lines.Count;
        var pageRows = lines.Skip(skip).Take(take).ToList();

        return IvMasterOperationResult<PoInquiryPage<PoDeliveryPerformanceLineRow>>.Ok(
            new PoInquiryPage<PoDeliveryPerformanceLineRow> { Rows = pageRows, TotalCount = total });
    }

    public async Task<IvMasterOperationResult<PoInquiryPage<PoDeliveryPerformanceRow>>> GetDeliveryPerformanceSummaryAsync(
        string menuCode,
        PoInquiryQuery query,
        CancellationToken cancellationToken = default)
    {
        var gate = await GateAsync(menuCode, cancellationToken);
        if (!gate.Succeeded)
        {
            return Fail<PoInquiryPage<PoDeliveryPerformanceRow>>(gate);
        }

        var prepared = query ?? new PoInquiryQuery();
        if (string.IsNullOrWhiteSpace(prepared.WorkbenchPreset))
        {
            prepared.WorkbenchPreset = PoInquiryWorkbenchPresets.AllOpen;
        }

        var (skip, take) = Page(prepared);
        var asOf = prepared.AsOfDate?.Date ?? DateTime.Today;

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var company = gate.CompanyCode!;
        var branch = gate.BranchCode!;

        // Supplier KPIs always evaluate ETA within the selected due period and retain every
        // qualifying due line, independent of the line-grid preset/status filter.
        var kpiQuery = new PoInquiryQuery
        {
            DateFrom = prepared.DateFrom,
            DateTo = prepared.DateTo,
            SuppCode = prepared.SuppCode,
            BuyerCode = prepared.BuyerCode,
            SearchText = prepared.SearchText,
            ItemCode = prepared.ItemCode,
            Warehouse = prepared.Warehouse,
            DeliveryDateBasis = PoDeliveryDateBases.Eta,
            WorkbenchPreset = PoInquiryWorkbenchPresets.All,
            AsOfDate = prepared.AsOfDate
        };
        var lines = await LoadDeliveryPerformanceLinesAsync(db, company, branch, kpiQuery, asOf, cancellationToken);
        var grouped = GroupDeliveryPerformanceBySupplier(lines)
            .OrderBy(x => x.SuppCode)
            .ToList();

        var total = grouped.Count;
        var pageRows = grouped.Skip(skip).Take(take).ToList();

        return IvMasterOperationResult<PoInquiryPage<PoDeliveryPerformanceRow>>.Ok(
            new PoInquiryPage<PoDeliveryPerformanceRow> { Rows = pageRows, TotalCount = total });
    }

    public async Task<IvMasterOperationResult<IReadOnlyList<PoDeliveryPerformanceReceiptRow>>> GetDeliveryPerformanceReceiptsAsync(
        string menuCode,
        string poNo,
        short poRelNo,
        short line,
        DateTime? asOfDate = null,
        CancellationToken cancellationToken = default)
    {
        var gate = await GateAsync(menuCode, cancellationToken);
        if (!gate.Succeeded)
        {
            return Fail<IReadOnlyList<PoDeliveryPerformanceReceiptRow>>(gate);
        }

        var asOf = asOfDate?.Date ?? DateTime.Today;
        var no = (poNo ?? string.Empty).Trim();
        if (no.Length == 0)
        {
            return IvMasterOperationResult<IReadOnlyList<PoDeliveryPerformanceReceiptRow>>.Ok([]);
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var company = gate.CompanyCode!;
        var branch = gate.BranchCode!;

        var poLine = await db.PoOrderDetails.AsNoTracking()
            .Where(x => x.CompanyCode == company
                        && x.BranchCode == branch
                        && x.PoNo == no
                        && x.PoRelNo == poRelNo
                        && x.Line == line)
            .Select(x => new { x.PoPurQty, x.EtaDate })
            .FirstOrDefaultAsync(cancellationToken);

        if (poLine is null || poLine.PoPurQty <= 0m)
        {
            return IvMasterOperationResult<IReadOnlyList<PoDeliveryPerformanceReceiptRow>>.Ok([]);
        }

        var movements = await LoadPostedDeliveryMovementsAsync(
            db, company, branch, [(no, poRelNo, line)], asOf, cancellationToken);
        var walk = PoDeliveryPerformanceCalc.WalkReceipts(
            poLine.PoPurQty,
            poLine.EtaDate,
            movements.GetValueOrDefault((no, poRelNo, line)) ?? []);

        return IvMasterOperationResult<IReadOnlyList<PoDeliveryPerformanceReceiptRow>>.Ok(walk.Receipts);
    }

    private async Task<List<PoDeliveryPerformanceLineRow>> LoadDeliveryPerformanceLinesAsync(
        AppDbContext db,
        string company,
        string branch,
        PoInquiryQuery prepared,
        DateTime asOf,
        CancellationToken cancellationToken)
    {
        var spine = await LoadDeliveryPerformanceSpineAsync(db, company, branch, prepared, cancellationToken);
        if (spine.Count == 0)
        {
            return [];
        }

        var keys = spine.Select(x => (x.PoNo, x.PoRelNo, x.Line)).ToList();
        var movementsByKey = await LoadPostedDeliveryMovementsAsync(
            db, company, branch, keys, asOf, cancellationToken);

        var rows = new List<PoDeliveryPerformanceLineRow>(spine.Count);
        foreach (var s in spine)
        {
            var net = PoOrderCalc.ComputeNetReceived(s.RecvQty, s.ReturnQty);
            var movements = movementsByKey.GetValueOrDefault((s.PoNo, s.PoRelNo, s.Line)) ?? [];
            var walk = PoDeliveryPerformanceCalc.WalkReceipts(s.PoPurQty, s.EtaDate, movements);
            var status = PoDeliveryPerformanceCalc.ResolveStatus(
                s.PoPurQty, s.BalanceQty, net, s.EtaDate, walk.FullyReceivedDate, asOf);

            if (!PoDeliveryPerformanceCalc.MatchesPreset(
                    prepared.WorkbenchPreset,
                    s.PoPurQty,
                    s.BalanceQty,
                    net,
                    s.EtaDate,
                    walk.FullyReceivedDate,
                    asOf))
            {
                continue;
            }

            if (!PoDeliveryPerformanceCalc.MatchesStatusFilter(prepared.Status, status))
            {
                continue;
            }

            rows.Add(new PoDeliveryPerformanceLineRow
            {
                SuppCode = s.VendCode,
                SuppName = s.VendName,
                PoNo = s.PoNo,
                PoRelNo = s.PoRelNo,
                PoDate = s.PoDate,
                Line = s.Line,
                ICode = s.ICode,
                IDesc = s.IDesc,
                Buyer = s.Buyer,
                ToWarehouse = s.ToWarehouse,
                PoPurQty = s.PoPurQty,
                NetReceivedQty = net,
                BalanceQty = s.BalanceQty,
                EtaDate = s.EtaDate,
                FirstGrnDate = walk.FirstGrnDate,
                LastGrnDate = walk.LastGrnDate,
                FullyReceivedDate = walk.FullyReceivedDate,
                DaysLate = PoDeliveryPerformanceCalc.ComputeOpenDaysLate(s.BalanceQty, s.EtaDate, asOf),
                CompletionDaysLate = PoDeliveryPerformanceCalc.ComputeCompletionDaysLate(
                    walk.FullyReceivedDate, s.EtaDate),
                DeliveryStatus = status,
                OtifResult = walk.FullyReceivedDate is DateTime completedBy
                             && s.EtaDate is DateTime dueBy
                             && completedBy.Date <= dueBy.Date
                    ? "PASS"
                    : "FAIL",
                OnTimeReceivedQty = walk.OnTimeReceivedQty,
                LateReceivedQty = walk.LateReceivedQty,
                GrBatchCount = walk.GrBatchCount,
                SingleBatchNo = walk.SingleBatchNo
            });
        }

        return rows
            .OrderByDescending(x => x.PoDate)
            .ThenByDescending(x => x.PoNo)
            .ThenBy(x => x.Line)
            .ToList();
    }

    private static async Task<List<DeliverySpineRow>> LoadDeliveryPerformanceSpineAsync(
        AppDbContext db,
        string company,
        string branch,
        PoInquiryQuery prepared,
        CancellationToken cancellationToken)
    {
        var maxRel =
            from o in db.PoOrders.AsNoTracking()
            where o.CompanyCode == company && o.BranchCode == branch
            group o by o.PoNo into g
            select new { PoNo = g.Key, MaxRel = g.Max(x => x.PoRelNo) };

        var lines =
            from h in db.PoOrders.AsNoTracking()
            join m in maxRel
                on new { h.PoNo, h.PoRelNo } equals new { m.PoNo, PoRelNo = m.MaxRel }
            from line in h.Details
            where h.CompanyCode == company
                  && h.BranchCode == branch
                  && h.Status != PoOrderStatuses.Cancelled
                  && line.EtaDate != null
                  && line.PoPurQty > 0m
            select new { h, line };

        lines = UsesPoDateBasis(prepared.DeliveryDateBasis)
            ? ApplyNullableDate(lines, x => x.h.PoDate, prepared)
            : ApplyNullableDate(lines, x => x.line.EtaDate, prepared);
        lines = ApplyText(lines, x => x.h.VendCode, prepared.SuppCode);
        lines = ApplyText(lines, x => x.h.Buyer, prepared.BuyerCode);
        lines = ApplyText(lines, x => x.line.ICode, prepared.ItemCode);
        lines = ApplyText(lines, x => x.line.ToWarehouse, prepared.Warehouse);

        return await lines
            .Select(x => new DeliverySpineRow
            {
                PoNo = x.h.PoNo,
                PoRelNo = x.h.PoRelNo,
                PoDate = x.h.PoDate,
                VendCode = x.h.VendCode,
                VendName = x.h.VendName,
                Buyer = x.h.Buyer,
                Line = x.line.Line,
                ICode = x.line.ICode,
                IDesc = x.line.IDesc,
                ToWarehouse = x.line.ToWarehouse,
                PoPurQty = x.line.PoPurQty,
                RecvQty = x.line.RecvQty,
                ReturnQty = x.line.ReturnQty,
                BalanceQty = x.line.BalanceQty,
                EtaDate = x.line.EtaDate!.Value
            })
            .ToListAsync(cancellationToken);
    }

    private static bool UsesPoDateBasis(string? dateBasis) =>
        string.Equals(
            Normalize(dateBasis),
            PoDeliveryDateBases.PoDate,
            StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Posted GR/NG for the filtered PO keys, AsOf-clipped. Uses PoNo set join (not unbounded IN of composites).
    /// </summary>
    private async Task<Dictionary<(string PoNo, short Rel, short Line), List<PoDeliveryPerformanceCalc.ReceiptMovement>>>
        LoadPostedDeliveryMovementsAsync(
            AppDbContext db,
            string company,
            string branch,
            List<(string PoNo, short Rel, short Line)> keys,
            DateTime asOf,
            CancellationToken cancellationToken)
    {
        var result = new Dictionary<(string, short, short), List<PoDeliveryPerformanceCalc.ReceiptMovement>>();
        if (keys.Count == 0)
        {
            return result;
        }

        var poNos = keys.Select(x => x.PoNo).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var asOfExclusive = asOf.Date.AddDays(1);

        var raw = await (
            from d in db.IvTrxBatchDetails.AsNoTracking()
            join b in db.IvTrxBatches.AsNoTracking() on d.BatchId equals b.Id
            where d.CompanyCode == company
                  && d.BranchCode == branch
                  && GoodsReceiptTrxTypes.Contains(d.TrxType)
                  && b.BatchStatus == IvBatchStatuses.Posted
                  && d.PoNo != null
                  && poNos.Contains(d.PoNo)
                  && b.TrxDtTime < asOfExclusive
            select new
            {
                PoNo = d.PoNo!,
                Rel = d.PoRelNo ?? (short)0,
                Line = d.PoLineNo ?? (short)0,
                b.BatchNo,
                b.TrxDtTime,
                d.TrxLineNo,
                DetailId = d.Id,
                Qty = d.ToPurQty ?? 0m
            }).ToListAsync(cancellationToken);

        var keySet = keys.ToHashSet();
        foreach (var row in raw)
        {
            var key = (row.PoNo, row.Rel, row.Line);
            if (!keySet.Contains(key))
            {
                continue;
            }

            if (!result.TryGetValue(key, out var list))
            {
                list = [];
                result[key] = list;
            }

            list.Add(new PoDeliveryPerformanceCalc.ReceiptMovement(
                row.BatchNo, row.TrxDtTime, row.TrxLineNo, row.DetailId, row.Qty));
        }

        return result;
    }

    private static List<PoDeliveryPerformanceRow> GroupDeliveryPerformanceBySupplier(
        IReadOnlyList<PoDeliveryPerformanceLineRow> lines)
    {
        return lines
            .GroupBy(x => NormalizeKey(x.SuppCode), StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var dueLines = g.ToList();
                // A later vendor return can reopen BalanceQty without erasing the historical full
                // receipt date. Punctuality therefore follows that delivery event, not current status.
                var completed = dueLines.Where(x => x.FullyReceivedDate is not null).ToList();
                var onTime = completed.Count(x =>
                    x.EtaDate is DateTime eta && x.FullyReceivedDate is DateTime fully
                    && fully.Date <= eta.Date);
                var late = completed.Count(x =>
                    x.EtaDate is DateTime eta && x.FullyReceivedDate is DateTime fully
                    && fully.Date > eta.Date);
                var otif = onTime;
                var lateDays = completed
                    .Where(x => x.CompletionDaysLate is > 0)
                    .Select(x => x.CompletionDaysLate!.Value)
                    .ToList();
                var name = g.Select(x => x.SuppName).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n))
                           ?? g.First().SuppName;
                return new PoDeliveryPerformanceRow
                {
                    SuppCode = g.Key.Length == 0 ? null : g.Key,
                    SuppName = name,
                    PurchaseOrderCount = g.Select(x => x.PoNo).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                    PoLinesEvaluated = dueLines.Count,
                    DueLines = dueLines.Count,
                    CompletedLines = completed.Count,
                    PartialLines = g.Count(x =>
                        string.Equals(x.DeliveryStatus, PoDeliveryPerformanceStatuses.PartiallyReceived, StringComparison.OrdinalIgnoreCase)),
                    OrderedQty = g.Sum(x => x.PoPurQty),
                    ReceivedQty = g.Sum(x => x.NetReceivedQty),
                    InFullLines = dueLines.Count(x => x.BalanceQty <= 0m),
                    OtifLines = otif,
                    OpenOverdueLines = dueLines.Count(x => x.DaysLate is > 0),
                    OnTimeLines = onTime,
                    LateLines = late,
                    OnTimePct = completed.Count > 0
                        ? (decimal)onTime / completed.Count * 100m
                        : null,
                    CompletedOnTimePct = completed.Count > 0
                        ? (decimal)onTime / completed.Count * 100m
                        : null,
                    InFullPct = dueLines.Count > 0
                        ? (decimal)dueLines.Count(x => x.BalanceQty <= 0m) / dueLines.Count * 100m
                        : null,
                    OtifPct = dueLines.Count > 0
                        ? (decimal)otif / dueLines.Count * 100m
                        : null,
                    AvgDaysLate = lateDays.Count > 0 ? (decimal)lateDays.Average() : null,
                    MaxDaysLate = lateDays.Count > 0 ? lateDays.Max() : null,
                    AvgCompletedDaysLate = lateDays.Count > 0 ? (decimal)lateDays.Average() : null,
                    MaxCompletedDaysLate = lateDays.Count > 0 ? lateDays.Max() : null
                };
            })
            .ToList();
    }

    private sealed class DeliverySpineRow
    {
        public string PoNo { get; init; } = string.Empty;
        public short PoRelNo { get; init; }
        public DateTime? PoDate { get; init; }
        public string? VendCode { get; init; }
        public string? VendName { get; init; }
        public string? Buyer { get; init; }
        public short Line { get; init; }
        public string? ICode { get; init; }
        public string? IDesc { get; init; }
        public string? ToWarehouse { get; init; }
        public decimal PoPurQty { get; init; }
        public decimal RecvQty { get; init; }
        public decimal ReturnQty { get; init; }
        public decimal BalanceQty { get; init; }
        public DateTime EtaDate { get; init; }
    }
}
