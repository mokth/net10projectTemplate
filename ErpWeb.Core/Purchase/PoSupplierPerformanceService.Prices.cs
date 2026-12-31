using ErpWeb.Core.Menus;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Purchase;
using Microsoft.EntityFrameworkCore;
using static ErpWeb.Core.Purchase.PoSupplierPerformanceCalc;
using static ErpWeb.Core.Purchase.PoSupplierPerformanceMetric;
using static ErpWeb.Core.Purchase.PoSupplierPerformanceSection;
using static ErpWeb.Core.Purchase.PoSupplierPerformanceState;

namespace ErpWeb.Core.Purchase;

public sealed partial class PoSupplierPerformanceService
{
    private sealed record InvoiceFact(string Item, string? SupplierName, string? Description, byte[] Version, InvoicePriceInput Price);
    private sealed record HistoryFact(string Vendor, string? Name, string Type, string DocNo, DateTime Date, string? Item,
        short? Line, string? Currency, decimal? Amount, byte[] Version);

    private async Task ReadPriceEvidenceAsync(AppDbContext db, PoSupplierPerformanceQuery query, Gate gate, Dataset data,
        CancellationToken ct)
    {
        if (gate.Cost(query, InvoicePriceMenus))
            await ReadInvoicePricesAsync(db, query, gate, data, ct);
        else
            data.States[InvoicePrices] = Restricted;

        if (query.Origin == PoSupplierPerformanceOrigin.Rfq && !query.SourcingId.HasValue)
            data.States[ListedPrices] = NotApplicable;
        else if (gate.Cost(query, ListPriceMenus))
            await ReadListedPricesAsync(db, query, gate, data, ct);
        else
            data.States[ListedPrices] = Restricted;

        await ReadPurchaseHistoryAsync(db, query, gate, data, ct);
    }

    private async Task ReadInvoicePricesAsync(AppDbContext db, PoSupplierPerformanceQuery query, Gate gate, Dataset data, CancellationToken ct)
    {
        var from = query.DateFrom!.Value;
        var end = query.DateTo!.Value;
        var twelveMonths = gate.Today.AddMonths(-12);
        var first = from < twelveMonths ? from : twelveMonths;
        var last = gate.Today.AddDays(1);
        var invoiceFacts = await BoundedAsync(from invoice in db.PoInvoices.AsNoTracking()
            from line in invoice.Details
            where invoice.CompanyCode == gate.Company && invoice.BranchCode == gate.Branch
                && invoice.Type == PoInvoiceTypes.Invoice && invoice.Status == PoInvoiceStatuses.Posted
                && invoice.DeletedAtUtc == null && invoice.DocDate >= first && invoice.DocDate < last
                && (query.Mode == PoSupplierPerformanceMode.ByItem || invoice.VendorCode == query.SupplierCode)
                && (query.ItemCode == null || line.ICode == query.ItemCode) && line.ICode != "" && line.Qty > 0m
            orderby invoice.DocDate descending, invoice.DocNo descending, line.Line descending
            select new InvoiceFact(line.ICode, invoice.VendorName, line.IDesc, invoice.RowVersion,
                new InvoicePriceInput(invoice.DocNo, line.Line, invoice.DocDate, invoice.VendorCode, invoice.Currency,
                    line.SellingUom, line.StdUom, line.Qty, line.StdQty, line.StdCustPsize, invoice.CurrRate, line.NetAmount)), data, ct);

        var credits = new List<CreditPriceInput>();
        foreach (var invoices in invoiceFacts.Select(fact => fact.Price.DocNo).Distinct(StringComparer.OrdinalIgnoreCase).Chunk(KeyBatchSize))
        {
            var chunk = await BoundedAsync(from credit in db.PoInvoices.AsNoTracking()
                from line in credit.Details
                where credit.CompanyCode == gate.Company && credit.BranchCode == gate.Branch
                    && credit.Type == PoInvoiceTypes.CreditNote && credit.Status == PoInvoiceStatuses.Posted
                    && credit.DeletedAtUtc == null && credit.DocDate < last && credit.InvNo != null && invoices.Contains(credit.InvNo)
                    && line.ReferencedInvoiceLineNo != null
                orderby credit.DocNo, line.Line
                select new CreditPriceInput(credit.DocNo, line.Line, credit.InvNo!, line.ReferencedInvoiceLineNo!.Value,
                    credit.DocDate, credit.VendorCode, credit.Currency, line.NetAmount), data, ct);
            credits.AddRange(chunk);
            if (credits.Count > MaxSourceRows) throw new ReadLimitException();
        }
        var creditByInvoice = credits.ToLookup(credit => (Clean(credit.InvoiceNo), credit.InvoiceLine));
        var sourceMenus = PriceSources(query, InvoicePriceMenus);
        foreach (var supplier in invoiceFacts.Where(fact => IsKnownCode(fact.Price.Vendor))
                     .GroupBy(fact => fact.Price.Vendor, StringComparer.OrdinalIgnoreCase))
        {
            var candidate = data.Supplier(supplier.Key, supplier.First().SupplierName);
            var rows = new List<PoSupplierPerformanceEvidence>();
            var figures = new List<PoSupplierPerformanceFigure>();
            foreach (var item in supplier.GroupBy(fact => (Code: Clean(fact.Item), Uom: Clean(fact.Price.StdUom))))
            {
                var normalized = item.Select(fact => NormalizeInvoice(fact.Price,
                    creditByInvoice[(Clean(fact.Price.DocNo), fact.Price.Line)], gate.Today)).ToArray();
                var range = normalized.Where(price => Within(price.Invoice.Date, from, end)).ToArray();
                var year = normalized.Where(price => Within(price.Invoice.Date, twelveMonths, gate.Today)).ToArray();
                var unit = $"MYR/{item.Key.Uom} · {item.Key.Code}";
                var stats = SummarizePrices(range);
                var annual = SummarizePrices(year);
                figures.AddRange([
                    new(InvoiceSamples, stats.Samples, item.Key.Code), new(LatestPrice, stats.LatestUnitPrice, unit, Date: stats.LatestDate),
                    new(PriorPrice, stats.PriorUnitPrice, unit), new(MinimumPrice, stats.MinUnitPrice, unit),
                    new(MaximumPrice, stats.MaxUnitPrice, unit), new(WeightedPrice, stats.WeightedUnitPrice, unit),
                    new(TwelveMonthLow, annual.MinUnitPrice, unit, Date: twelveMonths)]);
                foreach (var price in normalized)
                {
                    var invoice = price.Invoice;
                    var inRange = Within(invoice.Date, from, end);
                    var metrics = new List<PoSupplierPerformanceMetric>();
                    if (inRange)
                    {
                        if (price.LocalUnitPrice.HasValue) metrics.AddRange([InvoiceSamples, LatestPrice, PriorPrice, MinimumPrice, MaximumPrice, WeightedPrice]);
                        else metrics.Add(Exceptions);
                    }
                    if (price.LocalUnitPrice.HasValue && Within(invoice.Date, twelveMonths, gate.Today)) metrics.Add(TwelveMonthLow);
                    if (metrics.Count == 0) continue;
                    rows.Add(new($"INV/{invoice.DocNo}/{invoice.Line}", candidate.Key, item.Key.Code, invoice.Date,
                        "INV", invoice.DocNo, null, invoice.Line, price.Exclusion, metrics)
                    {
                        CanNavigate = true, Quantity = invoice.Qty, Uom = invoice.PurchaseUom, Amount = invoice.Net,
                        Currency = invoice.Currency, StandardQuantity = price.StdQuantity, StandardUom = invoice.StdUom,
                        UnitPrice = price.LocalUnitPrice, ExchangeRate = invoice.FxRate, AdjustedLocalAmount = price.LocalSpend,
                        Basis = inRange ? "Posted invoice, linked credits through business date" : "12-month price reference",
                        TrendUnit = unit
                    });
                    rows.AddRange(price.Credits.Select(credit => new PoSupplierPerformanceEvidence(
                        $"QCN/{credit.DocNo}/{credit.Line}", candidate.Key, item.Key.Code, credit.Date, "QTYCN",
                        credit.DocNo, null, credit.Line, $"Linked to {invoice.DocNo} line {invoice.Line}", metrics)
                    {
                        CanNavigate = true, Amount = credit.Net, Currency = credit.Currency, PeriodDate = invoice.Date,
                        Basis = "Quantity credit note linked to invoice line", TrendUnit = unit
                    }));
                }
                foreach (var month in range.GroupBy(price => Month(price.Invoice.Date)))
                {
                    var monthly = SummarizePrices(month);
                    data.Trends.Add(new(candidate.Key, InvoicePrices, month.Key,
                        [new(InvoiceSamples, monthly.Samples, unit), new(WeightedPrice, monthly.WeightedUnitPrice, unit)]));
                }
                data.SourceVersions.AddRange(item.Select(fact => $"INV/{fact.Price.DocNo}/{Convert.ToHexString(fact.Version)}"));
            }
            candidate.Sections[InvoicePrices] = new(rows.Count == 0 ? NoData : Available, figures, rows, sourceMenus);
        }
    }

    private async Task ReadListedPricesAsync(AppDbContext db, PoSupplierPerformanceQuery query, Gate gate, Dataset data, CancellationToken ct)
    {
        var listed = await BoundedAsync(db.PoVendorByItems.AsNoTracking()
            .Where(row => row.CompanyCode == gate.Company && (row.BranchCode == gate.Branch || row.BranchCode == null || row.BranchCode == "")
                && row.Vendor != null && row.Vendor != "" && row.ICode != null && row.ICode != ""
                && (query.Mode == PoSupplierPerformanceMode.ByItem || row.Vendor == query.SupplierCode)
                && (query.ItemCode == null || row.ICode == query.ItemCode))
            .OrderBy(row => row.Id)
            .Select(row => new
            {
                row.Id, row.BranchCode, row.ICode, row.Vendor, row.UnitPrice, row.Status, row.PurUom, row.PackSize,
                row.Currency, row.LeadTime, row.ModifiedDate, row.CreatedDate, row.RowVersion
            }), data, ct);
        var active = listed.Where(row => PoPriceNormalizationCalc.IsVendorItemActive(row.Status)).ToArray();
        var currencies = active.Where(row => row.UnitPrice > 0m).Select(row => Clean(row.Currency))
            .Where(currency => currency is not null).Distinct(StringComparer.Ordinal).ToArray();
        var comparisonCurrency = query.Currency ?? (currencies.Length == 1 ? currencies[0] : null);
        var item = query.ItemCode is null ? null : await db.IvStockMasters.AsNoTracking()
            .Where(row => row.CompanyCode == gate.Company && row.ICode == query.ItemCode)
            .Select(row => new { row.StdUom, row.PurUom, row.PurStdPackSize, row.IsActive }).SingleOrDefaultAsync(ct);
        var stdQty = 0m;
        if (item?.IsActive == true && query.RequestedQty is decimal qty)
        {
            var pack = SameCode(query.RequestedUom, item.StdUom) ? 1m
                : SameCode(query.RequestedUom, item.PurUom) ? item.PurStdPackSize.GetValueOrDefault() : 0m;
            TryStandardQuantity(qty, 0m, pack, query.RequestedUom, item.StdUom, out stdQty);
        }
        var sources = PriceSources(query, ListPriceMenus);
        foreach (var supplier in active.GroupBy(row => row.Vendor!, StringComparer.OrdinalIgnoreCase))
        {
            var candidate = data.Supplier(supplier.Key);
            var priceRows = new List<PoSupplierPerformanceEvidence>();
            foreach (var stock in supplier.GroupBy(row => row.ICode, StringComparer.OrdinalIgnoreCase))
            {
                var row = stock.OrderByDescending(value => SameCode(value.BranchCode, gate.Branch))
                    .ThenByDescending(value => SameCode(value.PurUom, query.RequestedUom))
                    .ThenByDescending(value => value.UnitPrice > 0m)
                    .ThenByDescending(value => value.Id).First();
                var offer = EvaluateListedOffer(new ListedPriceInput(row.Id, candidate.Key, row.UnitPrice, row.Currency,
                    row.PurUom, item?.StdUom, row.PackSize, row.LeadTime, row.ModifiedDate ?? row.CreatedDate),
                    comparisonCurrency, stdQty, query.RequiredDate, gate.Today);
                if (query.Mode == PoSupplierPerformanceMode.ByItem) candidate.Offers[ListedPrices] = offer;
                priceRows.Add(new($"LIST/{row.Id}", candidate.Key, row.ICode, row.ModifiedDate ?? row.CreatedDate, null, null,
                    null, null, offer.Exclusion, [ListedPrice, ComparableUnitPrice, LandedTotal, ExpectedDate, Savings])
                {
                    Amount = row.UnitPrice, Currency = row.Currency, Uom = row.PurUom, UnitPrice = offer.UnitPrice,
                    StandardQuantity = stdQty > 0m ? stdQty : null, StandardUom = item?.StdUom, ExpectedDate = offer.ExpectedDate,
                    Basis = "Listed price. Tax, charges and MOQ unverified."
                });
                data.SourceVersions.Add($"LIST/{row.Id}/{Convert.ToHexString(row.RowVersion)}");
            }
            var display = priceRows.Count == 1 ? priceRows[0] : null;
            candidate.Sections[ListedPrices] = new(Available, display is null ? []
                : [new(ListedPrice, display.Amount, $"{display.Currency}/{display.Uom}"),
                    new(ComparableUnitPrice, display.UnitPrice, $"{display.Currency}/{display.StandardUom}"),
                    new(ExpectedDate, null, Date: display.ExpectedDate)],
                priceRows, sources, comparisonCurrency is null && currencies.Length > 1 ? "Select one currency for listed-price comparisons." : null);
        }
    }

    private async Task ReadPurchaseHistoryAsync(AppDbContext db, PoSupplierPerformanceQuery query, Gate gate, Dataset data, CancellationToken ct)
    {
        if (query.Mode != PoSupplierPerformanceMode.BySupplier)
        {
            data.States[PurchaseHistory] = NotApplicable;
            return;
        }
        var from = query.DateFrom!.Value;
        var through = query.DateTo!.Value.AddDays(1);
        var facts = new List<HistoryFact>();
        var contributingMenus = new HashSet<string>(StringComparer.Ordinal);
        var invoiceQuery = db.PoInvoices.AsNoTracking().Where(invoice => invoice.CompanyCode == gate.Company
            && invoice.BranchCode == gate.Branch && invoice.VendorCode == query.SupplierCode
            && invoice.Status == PoInvoiceStatuses.Posted && invoice.Type == PoInvoiceTypes.Invoice && invoice.DeletedAtUtc == null
            && invoice.DocDate >= from && invoice.DocDate < through);
        var cdnQuery = db.PoCdns.AsNoTracking().Where(note => note.CompanyCode == gate.Company && note.BranchCode == gate.Branch
            && note.VendorCode == query.SupplierCode && note.Status == PoCdnStatuses.Posted && note.DeletedAtUtc == null
            && note.SelfBilled != true && note.DocDate >= from && note.DocDate < through);

        foreach (var (type, menu) in new[] { (PoInvoiceTypes.Invoice, MenuCodes.PurchaseInvoice),
                     (PoCdnTypes.CreditNote, MenuCodes.PurchaseCreditNote), (PoCdnTypes.DebitNote, MenuCodes.PurchaseDebitNote) })
        {
            if (!gate.Read(menu)) continue;
            var cost = gate.Cost(query, [menu, MenuCodes.PurchasePriceAnalysis]);
            IQueryable<HistoryFact> selection;
            if (type == PoInvoiceTypes.Invoice)
            {
                selection = query.ItemCode is null
                    ? invoiceQuery.OrderBy(row => row.DocDate).ThenBy(row => row.DocNo).Select(row => new HistoryFact(row.VendorCode,
                        row.VendorName, type, row.DocNo, row.DocDate, null, null, cost ? row.Currency : null,
                        cost ? row.TotAmnt : null, row.RowVersion))
                    : from row in invoiceQuery from line in row.Details
                      where line.ICode == query.ItemCode
                      orderby row.DocDate, row.DocNo, line.Line
                      select new HistoryFact(row.VendorCode, row.VendorName, type, row.DocNo, row.DocDate, line.ICode, line.Line,
                          cost ? row.Currency : null, cost ? line.NetAmount : null, row.RowVersion);
            }
            else
            {
                var notes = cdnQuery.Where(row => row.Type == type);
                selection = query.ItemCode is null
                    ? notes.OrderBy(row => row.DocDate).ThenBy(row => row.DocNo).Select(row => new HistoryFact(row.VendorCode,
                        row.VendorName, type, row.DocNo, row.DocDate, null, null, cost ? row.Currency : null,
                        cost ? row.TotAmnt : null, row.RowVersion))
                    : from row in notes from line in row.Details where line.ICode == query.ItemCode
                      orderby row.DocDate, row.DocNo, line.Line
                      select new HistoryFact(row.VendorCode, row.VendorName, type, row.DocNo, row.DocDate, line.ICode, (short)line.Line,
                          cost ? row.Currency : null, cost ? line.NetAmount : null, row.RowVersion);
            }
            var documents = await BoundedAsync(selection, data, ct);
            if (documents.Count == 0) continue;
            facts.AddRange(documents);
            contributingMenus.Add(menu);
            if (cost)
                foreach (var source in PriceSources(query, [MenuCodes.PurchasePriceAnalysis])) contributingMenus.Add(source);
        }
        if (facts.Count == 0) return;
        var first = facts[0];
        var candidate = data.Supplier(first.Vendor, first.Name);
        var evidence = facts.Select(row => new PoSupplierPerformanceEvidence($"H/{row.Type}/{row.DocNo}/{row.Line}", candidate.Key,
            row.Item, row.Date, row.Type, row.DocNo, null, row.Line, "Posted", row.Amount.HasValue ? [PurchaseAmount] : [])
        {
            CanNavigate = true, Amount = row.Amount, Currency = row.Currency,
            Basis = row.Line.HasValue ? "Line net" : "Document total",
            TrendUnit = row.Amount.HasValue ? HistoryUnit(row.Type, row.Currency) : null
        }).OrderByDescending(row => row.Date).ThenBy(row => row.Key, StringComparer.Ordinal).ToArray();
        var amounts = facts.Where(row => row.Amount.HasValue);
        candidate.Sections[PurchaseHistory] = new(Available, amounts.GroupBy(row => (row.Type, row.Currency))
            .Select(group => new PoSupplierPerformanceFigure(PurchaseAmount, group.Sum(row => row.Amount), HistoryUnit(group.Key.Type, group.Key.Currency)))
            .ToArray(), evidence, contributingMenus.Order(StringComparer.Ordinal).ToArray());
        foreach (var month in amounts.GroupBy(row => Month(row.Date)))
            data.Trends.Add(new(candidate.Key, PurchaseHistory, month.Key, month.GroupBy(row => (row.Type, row.Currency))
                .Select(group => new PoSupplierPerformanceFigure(PurchaseAmount, group.Sum(row => row.Amount), HistoryUnit(group.Key.Type, group.Key.Currency))).ToArray()));
        data.SourceVersions.AddRange(facts.Select(row => $"H/{row.Type}/{row.DocNo}/{Convert.ToHexString(row.Version)}"));
    }

    private static string HistoryUnit(string type, string? currency) => $"{type} · {currency}";
}
