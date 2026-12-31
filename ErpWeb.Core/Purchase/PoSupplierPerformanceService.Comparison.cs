using ErpWeb.Core.Menus;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Purchase;
using Microsoft.EntityFrameworkCore;
using static ErpWeb.Core.Purchase.PoSupplierPerformanceCalc;
using static ErpWeb.Core.Purchase.PoSupplierPerformanceSection;
using static ErpWeb.Core.Purchase.PoSupplierPerformanceState;

namespace ErpWeb.Core.Purchase;

public sealed partial class PoSupplierPerformanceService
{
    private async Task<PoSupplierPerformanceQuery> ReadRfqAsync(
        AppDbContext db, PoSupplierPerformanceQuery query, Gate gate, Dataset data, CancellationToken ct)
    {
        if (!gate.Read(MenuCodes.PurchaseSourcing))
        {
            data.States[RfqOffers] = Restricted;
            return query;
        }
        if (!await sourcing.IsEnabledAuthoritativeAsync(db, gate.Company, lockRowForUpdate: false, cancellationToken: ct))
        {
            data.States[RfqOffers] = NotApplicable;
            return query;
        }
        var id = query.SourcingId!.Value;
        var header = await db.PoSourcingHdrs.AsNoTracking().FirstOrDefaultAsync(row =>
            row.CompanyCode == gate.Company && row.BranchCode == gate.Branch && row.SourcingId == id, ct);
        if (header is null || header.Status is PoSourcingStatuses.Cancelled or PoSourcingStatuses.Draft)
        {
            data.States[RfqOffers] = NotApplicable;
            return query;
        }
        var requirements = await BoundedAsync(db.PoSourcingLines.AsNoTracking().Where(row => row.CompanyCode == gate.Company
            && row.BranchCode == gate.Branch && row.SourcingId == id).OrderBy(row => row.LineNo), data, ct);
        var line = requirements.SingleOrDefault(row => row.SourcingLineId == query.SourcingLineId);
        if (line is null || line.OneTimeItemYn || !SameCode(line.ICode, query.ItemCode) || line.RequestedStdQty <= 0m
            || (query.RequestedQty.HasValue && (query.RequestedQty != line.RequestedQty || !SameCode(query.RequestedUom, line.RequestedUom)))
            || (query.RequiredDate.HasValue && query.RequiredDate != (line.RequiredDate ?? header.RequiredDate)?.Date)
            || (query.Currency is not null && !SameCode(query.Currency, header.BaseCurrency)))
        {
            data.States[RfqOffers] = NotApplicable;
            return query;
        }

        var effective = query with
        {
            RequestedQty = line.RequestedQty, RequestedUom = line.RequestedUom,
            RequiredDate = (line.RequiredDate ?? header.RequiredDate)?.Date, Currency = header.BaseCurrency
        };
        data.EffectiveQuery = effective;
        if (!gate.Cost(query, RfqPriceMenus))
        {
            data.States[RfqOffers] = Restricted;
            return effective;
        }

        var suppliers = await BoundedAsync(db.PoSourcingSuppliers.AsNoTracking().Where(row => row.CompanyCode == gate.Company
            && row.BranchCode == gate.Branch && row.SourcingId == id).OrderBy(row => row.SourcingSupplierId), data, ct);
        var quotes = await BoundedAsync(db.PoSourcingQuotes.AsNoTracking().Where(row => row.CompanyCode == gate.Company
            && row.BranchCode == gate.Branch && row.SourcingId == id).OrderBy(row => row.QuoteId), data, ct);
        var quoteLines = await BoundedAsync(db.PoSourcingQuoteLines.AsNoTracking().Where(row => row.CompanyCode == gate.Company
            && row.BranchCode == gate.Branch && row.SourcingId == id).OrderBy(row => row.QuoteLineId), data, ct);
        var linesByQuote = quoteLines.ToLookup(row => row.QuoteId);
        var quotesById = quotes.ToDictionary(row => row.QuoteId);
        foreach (var quote in quotes)
        {
            quote.Lines = linesByQuote[quote.QuoteId].ToList();
            data.SourceVersions.Add($"RFQ/{quote.QuoteId}/{Convert.ToHexString(quote.RowVersion)}");
        }
        var supplierById = suppliers.ToDictionary(row => row.SourcingSupplierId);
        var matrix = PoSourcingComparisonCalculator.Evaluate(header, requirements, suppliers, quotes, gate.Today);
        var selectedLine = matrix.Lines.Single(row => row.SourcingLineId == line.SourcingLineId);
        foreach (var supplierOffers in selectedLine.Offers.GroupBy(row => row.SourcingSupplierId))
        {
            if (!supplierById.TryGetValue(supplierOffers.Key, out var supplier)) continue;
            var offer = supplierOffers.OrderByDescending(row => row.QuoteRevNo).ThenByDescending(row => row.QuoteLineId).First();
            var quote = quotesById[offer.QuoteId];
            var candidate = IsKnownCode(supplier.SuppCode)
                ? data.Supplier(supplier.SuppCode!, supplier.SupplierName)
                : data.AdHoc(supplier.SourcingSupplierId, supplier.SupplierName);
            var evaluated = EvaluateRfqOffer(offer, candidate.Key, quote.ExpiryDate,
                supplier.ResponseStatus == PoSourcingSupplierResponseStatuses.Quoted, effective.RequiredDate, gate.Today);
            if (candidate.Offers.TryGetValue(RfqOffers, out var previous) && previous.Id > evaluated.Id) continue;
            candidate.Offers[RfqOffers] = evaluated;
            candidate.Sections[RfqOffers] = new(Available, [
                new(PoSupplierPerformanceMetric.ComparableUnitPrice, evaluated.UnitPrice, $"{header.BaseCurrency}/{line.StdUom}"),
                new(PoSupplierPerformanceMetric.LandedTotal, evaluated.Total, header.BaseCurrency),
                new(PoSupplierPerformanceMetric.ExpectedDate, null, Date: evaluated.ExpectedDate)],
                [new($"RFQ/{id}/{offer.QuoteLineId}", candidate.Key, query.ItemCode, quote.QuoteDate, "RFQ",
                    header.SourcingNo, offer.QuoteRevNo, selectedLine.LineNo, evaluated.Exclusion,
                    [PoSupplierPerformanceMetric.ComparableUnitPrice, PoSupplierPerformanceMetric.LandedTotal,
                        PoSupplierPerformanceMetric.ExpectedDate, PoSupplierPerformanceMetric.Savings])
                {
                    Quantity = line.RequestedQty, Uom = line.RequestedUom, StandardQuantity = line.RequestedStdQty,
                    StandardUom = line.StdUom, Amount = evaluated.Total, Currency = header.BaseCurrency,
                    UnitPrice = evaluated.UnitPrice, ExpectedDate = evaluated.ExpectedDate,
                    Basis = $"Comparable landed total at saved RFQ quantity · {quote.SupplierQuoteRef}"
                }], PriceSources(query, RfqPriceMenus));
        }
        return effective;
    }

    private async Task ReadProfilesAsync(AppDbContext db, PoSupplierPerformanceQuery query, Gate gate, Dataset data, CancellationToken ct)
    {
        if (!gate.Read(MenuCodes.PurchaseSupplierProfile))
        {
            data.States[SupplierProfile] = Restricted;
            return;
        }
        var codes = data.Candidates.Values.Select(candidate => candidate.SupplierCode)
            .Where(code => code is not null).Cast<string>();
        if (query.Mode == PoSupplierPerformanceMode.BySupplier) codes = codes.Append(query.SupplierCode!);
        foreach (var batch in codes.Distinct(StringComparer.OrdinalIgnoreCase).ToArray().Chunk(KeyBatchSize))
        {
            var profiles = await BoundedAsync(db.PoSuppliers.AsNoTracking().Where(row => row.CompanyCode == gate.Company && batch.Contains(row.SuppCode))
                .OrderBy(row => row.SuppCode).Select(row => new { row.SuppCode, row.SuppName, row.IsActive, row.PayCode, row.Tel }), data, ct);
            foreach (var profile in profiles)
            {
                var candidate = data.Supplier(profile.SuppCode, profile.SuppName);
                candidate.Name = profile.SuppName;
                candidate.Active = profile.IsActive;
                candidate.Term = profile.PayCode;
                candidate.Sections[SupplierProfile] = new(Available, [],
                    [new($"SUP/{profile.SuppCode}", candidate.Key, null, null, null, null, null, null, profile.Tel, [])
                    {
                        Basis = $"{(profile.IsActive ? "Active" : "History only")} · Terms {profile.PayCode ?? "Unavailable"}"
                    }], [MenuCodes.PurchaseSupplierProfile]);
            }
        }
    }

    private static void FinishCandidates(PoSupplierPerformanceQuery query, Gate gate, Dataset dataset)
    {
        foreach (var candidate in dataset.Candidates.Values)
        {
            foreach (var (section, offer) in candidate.Offers.ToArray())
            {
                if (candidate.SupplierCode is not null && candidate.Active != true)
                {
                    candidate.Offers[section] = offer with
                    {
                        Exclusion = candidate.Active == false ? "Inactive supplier" : "Supplier status is unverified"
                    };
                }
            }
        }

        var basis = query.SourcingId.HasValue ? RfqOffers : ListedPrices;
        var offers = dataset.Candidates.Values.Where(candidate => candidate.Offers.ContainsKey(basis))
            .Select(candidate => candidate.Offers[basis]).OrderBy(offer => offer.Id).ToArray();
        foreach (var candidate in dataset.Candidates.Values)
        {
            var delivery = ResolveEvidence(candidate.Otif, candidate, dataset, Delivery);
            var qa = ResolveEvidence(candidate.QualityScore, candidate, dataset, QualitySection);
            var returns = ResolveEvidence(candidate.ReturnScore, candidate, dataset, Returns);
            var reliability = ScoreReliability(delivery, candidate.DistinctOrders, qa, returns);
            var reliabilitySources = reliability.Components.Any(component => component.Name == "Quality")
                ? new[] { Delivery, QualitySection } : new[] { Delivery, Returns };
            AddGrade(Reliability, reliability, reliabilitySources, null);
            if (query.Mode != PoSupplierPerformanceMode.ByItem) continue;

            candidate.Offers.TryGetValue(basis, out var selected);
            var comparison = CompareOffers(offers, selected?.Id);
            if (selected is not null && candidate.Sections.TryGetValue(basis, out var offerSection))
            {
                var figures = offerSection.Figures.ToList();
                var currency = query.Currency ?? offerSection.Rows.FirstOrDefault()?.Currency;
                if (selected.Eligible && selected.Total.HasValue && basis == ListedPrices)
                    figures.Add(new(PoSupplierPerformanceMetric.LandedTotal, selected.Total, currency));
                if (comparison.Savings.HasValue)
                    figures.Add(new(PoSupplierPerformanceMetric.Savings, comparison.Savings, currency));
                candidate.Sections[basis] = offerSection with
                {
                    Figures = figures,
                    Rows = offerSection.Rows.Select(row => row with { Note = selected.Exclusion }).ToArray(),
                    SourceMenus = candidate.SupplierCode is null ? offerSection.SourceMenus
                        : [.. offerSection.SourceMenus, MenuCodes.PurchaseSupplierProfile]
                };
            }
            var price = comparison.PriceScore is decimal score
                && (gate.Read(MenuCodes.PurchaseSupplierProfile) || offers.All(offer => offer.SupplierKey.StartsWith("R:", StringComparison.Ordinal)))
                ? Evidence.Available(score, comparison.EligibleSuppliers)
                : ResolveEvidence(new(EvidenceState.NoData), candidate, dataset, basis);
            var lead = query.RequiredDate is DateTime required && selected?.ExpectedDate is DateTime eta
                ? Evidence.Available(eta.Date <= required.Date ? 100m : 0m, 1)
                : new Evidence(EvidenceState.NotApplicable);
            var terms = query.PreferredTerm is null ? new Evidence(EvidenceState.NotApplicable)
                : !gate.Read(MenuCodes.PurchaseSupplierProfile) ? new Evidence(EvidenceState.Restricted)
                : candidate.Term is null ? new Evidence(EvidenceState.NoData)
                : Evidence.Available(SameCode(query.PreferredTerm, candidate.Term) ? 100m : 0m, 1);
            var fit = ScorePurchaseFit(reliability, price, lead, terms);
            var fitSources = terms.Supported ? reliabilitySources.Append(basis).Append(SupplierProfile).ToArray()
                : reliabilitySources.Append(basis).ToArray();
            AddGrade(PurchaseFit, fit, fitSources, basis);

            void AddGrade(PoSupplierPerformanceSection section, AdvisoryScore scoreCard,
                PoSupplierPerformanceSection[] sources, PoSupplierPerformanceSection? comparisonSection)
            {
                var evidence = sources.Where(candidate.Sections.ContainsKey).SelectMany(source => candidate.Sections[source].Rows)
                    .DistinctBy(row => row.Key).ToArray();
                var requiredMenus = sources.Where(candidate.Sections.ContainsKey).SelectMany(source => candidate.Sections[source].SourceMenus);
                if (comparisonSection.HasValue)
                {
                    requiredMenus = requiredMenus.Concat(dataset.Candidates.Values
                        .Where(other => other.Sections.ContainsKey(comparisonSection.Value))
                        .SelectMany(other => other.Sections[comparisonSection.Value].SourceMenus));
                }
                var metrics = section == Reliability ? PoSupplierPerformanceMetric.Reliability : PoSupplierPerformanceMetric.PurchaseFit;
                candidate.Sections[section] = new(scoreCard.Value.HasValue ? Available : NoData,
                    [new(metrics, scoreCard.Value, "points")],
                    scoreCard.Value.HasValue ? evidence.Select(row => row with { Metrics = [metrics] }).ToArray() : [],
                    requiredMenus.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(), scoreCard.Reason,
                    new(scoreCard.Value, scoreCard.Grade, scoreCard.Reason, scoreCard.Components.Select(part =>
                        new PoSupplierPerformanceGradePart(part.Name, part.Weight, part.Value, part.Samples)).ToArray()));
            }
        }
    }

    private static Evidence ResolveEvidence(
        Evidence value, Candidate candidate, Dataset dataset, PoSupplierPerformanceSection section)
    {
        var state = candidate.Sections.TryGetValue(section, out var data) ? data.State : dataset.StateFor(section);
        return state switch
        {
            Restricted => new(EvidenceState.Restricted),
            Incomplete => new(EvidenceState.Incomplete),
            Unavailable => new(EvidenceState.Unavailable),
            NotApplicable => new(EvidenceState.NotApplicable),
            _ => value.Supported ? value : new(EvidenceState.NoData)
        };
    }
}
