namespace ErpWeb.Core.Purchase;

internal static class PoSupplierPerformanceCalc
{
    internal readonly record struct PoLineKey(string OrderNo, short Release, short Line);

    internal sealed record DeliveryInput(
        string OrderNo, DateTime? Eta, decimal Ordered, decimal Received, decimal Returned, decimal Balance,
        bool ForceClosedShort = false);

    internal sealed record DeliveryResult(
        DeliveryInput Line, PoDeliveryPerformanceCalc.GrWalkResult Walk, decimal NetReceived, bool Reconciled)
    {
        public int? CompletionDaysLate => Reconciled
            ? PoDeliveryPerformanceCalc.ComputeCompletionDaysLate(Walk.FullyReceivedDate, Line.Eta)
            : null;
    }

    internal sealed record DeliveryMetrics(
        int DueLines, int DistinctOrders, int OnTimeLines, int CompletedLines, int InFullLines,
        decimal? AverageLateDays, int? MaximumLateDays)
    {
        public decimal? OtifPercent => Percent(OnTimeLines, DueLines);
        public decimal? CompletedOnTimePercent => Percent(OnTimeLines, CompletedLines);
        public decimal? InFullPercent => Percent(InFullLines, DueLines);
    }

    internal static DeliveryResult AnalyzeDelivery(
        DeliveryInput line, IEnumerable<PoDeliveryPerformanceCalc.ReceiptMovement> receipts,
        decimal postedReturned, DateTime today)
    {
        var byDetail = receipts.Where(receipt => receipt.TrxDtTime.Date <= today.Date)
            .GroupBy(receipt => receipt.DetailId)
            .Select(group => group.Distinct().ToArray()).ToArray();
        var movements = byDetail.Select(group => group[0]).ToArray();
        var netReceived = PoOrderCalc.ComputeNetReceived(line.Received, line.Returned);
        var reconciled = line.Ordered > 0m && line.Returned >= 0m && netReceived >= 0m
            && line.Balance >= 0m && movements.All(receipt => receipt.DetailId > 0 && receipt.Qty > 0m)
            && byDetail.All(group => group.Length == 1)
            && PoOrderCalc.RoundQty(movements.Sum(receipt => PoOrderCalc.RoundQty(receipt.Qty)))
                == PoOrderCalc.RoundQty(line.Received)
            && PoOrderCalc.RoundQty(postedReturned) == PoOrderCalc.RoundQty(line.Returned)
            && PoOrderCalc.RoundQty(line.Balance) == PoOrderCalc.ComputeBalance(line.Ordered, line.Received, line.Returned);
        var walk = reconciled
            ? PoDeliveryPerformanceCalc.WalkReceipts(PoOrderCalc.RoundQty(line.Ordered), line.Eta, movements)
            : new PoDeliveryPerformanceCalc.GrWalkResult();
        return new DeliveryResult(line, walk, netReceived, reconciled);
    }

    internal static bool IsDue(DeliveryResult result, DateTime from, DateTime through, DateTime today) =>
        result.Reconciled && !result.Line.ForceClosedShort && result.Line.Eta is DateTime eta
        && eta.Date >= from.Date && eta.Date <= through.Date
        && (eta.Date < today.Date || (eta.Date == today.Date && result.Walk.FullyReceivedDate.HasValue));

    internal static DeliveryMetrics SummarizeDelivery(
        IEnumerable<DeliveryResult> results, DateTime from, DateTime through, DateTime today)
    {
        var due = results.Where(result => IsDue(result, from, through, today)).ToArray();
        var completed = due.Where(result => result.Walk.FullyReceivedDate.HasValue).ToArray();
        var lateDays = completed.Select(result => result.CompletionDaysLate.GetValueOrDefault())
            .Where(days => days > 0).ToArray();
        return new DeliveryMetrics(
            due.Length,
            due.Select(result => result.Line.OrderNo).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            completed.Count(result => result.CompletionDaysLate == 0),
            completed.Length,
            due.Count(result => result.Line.Balance <= 0m),
            lateDays.Length > 0 ? lateDays.Average(days => (decimal)days) : null,
            lateDays.Length > 0 ? lateDays.Max() : null);
    }

    internal readonly record struct ReceiptEvent(PoLineKey Line, DateTime Date);
    internal readonly record struct ReturnEvent(PoLineKey Line, int BatchId, DateTime Date);

    internal sealed record ReturnMetrics(int ReceiptLines, int ReturnedLines, int DocumentsInRange, bool Reconciled)
    {
        public decimal? IncidencePercent => Reconciled ? Percent(ReturnedLines, ReceiptLines) : null;
    }

    internal static ReturnMetrics SummarizeReturns(
        IEnumerable<ReceiptEvent> receipts, IEnumerable<ReturnEvent> returns,
        DateTime from, DateTime through, DateTime today)
    {
        var committedReceipts = receipts.Where(receipt => receipt.Date.Date <= today.Date).ToArray();
        var committedReturns = returns.Where(movement => movement.Date.Date <= today.Date).ToArray();
        var receiptCohort = committedReceipts.Where(receipt => InRange(receipt.Date, from, through))
            .GroupBy(receipt => receipt.Line)
            .ToDictionary(group => group.Key, group => group.Min(receipt => receipt.Date));
        var firstReceipt = committedReceipts.GroupBy(receipt => receipt.Line)
            .ToDictionary(group => group.Key, group => group.Min(receipt => receipt.Date));
        var linkedReturns = committedReturns.Where(movement => receiptCohort.ContainsKey(movement.Line)).ToArray();
        var returnedLines = linkedReturns.Where(movement => movement.Date >= receiptCohort[movement.Line])
            .Select(movement => movement.Line).Distinct().Count();
        var documents = committedReturns.Where(movement => InRange(movement.Date, from, through))
            .Select(movement => movement.BatchId).Distinct().Count();
        return new ReturnMetrics(receiptCohort.Count, returnedLines, documents,
            linkedReturns.All(movement => movement.Date >= firstReceipt[movement.Line]));
    }

    internal readonly record struct QualityDecision(long CaseId, long LineId, decimal Accepted, decimal Rejected);
    internal sealed record QualityMetrics(int FinalCases, int CleanCases, bool Reconciled)
    {
        public decimal? CleanPercent => Reconciled ? Percent(CleanCases, FinalCases) : null;
    }

    internal static QualityMetrics SummarizeQuality(IEnumerable<QualityDecision> decisions)
    {
        var lines = decisions.Distinct().ToArray();
        var reconciled = lines.All(line => line.Accepted >= 0m && line.Rejected >= 0m)
            && lines.GroupBy(line => line.LineId).All(group => group.Count() == 1);
        var cases = lines.Where(line => line.Accepted > 0m || line.Rejected > 0m)
            .GroupBy(line => line.CaseId).ToArray();
        return new QualityMetrics(cases.Length,
            cases.Count(group => group.All(line => line.Accepted > 0m && line.Rejected == 0m)),
            reconciled);
    }

    internal sealed record InvoicePriceInput(
        string DocNo, short Line, DateTime Date, string Vendor, string? Currency,
        string? PurchaseUom, string? StdUom, decimal Qty, decimal StdQty, decimal Pack, decimal FxRate, decimal Net);

    internal sealed record CreditPriceInput(
        string DocNo, short Line, string InvoiceNo, short InvoiceLine, DateTime Date,
        string Vendor, string? Currency, decimal Net);

    internal sealed record InvoicePriceResult(
        InvoicePriceInput Invoice, decimal? StdQuantity, decimal? LocalSpend, decimal? LocalUnitPrice,
        IReadOnlyList<CreditPriceInput> Credits, string? Exclusion);

    internal sealed record PriceMetrics(
        int Samples, decimal? LatestUnitPrice, decimal? PriorUnitPrice, decimal? MinUnitPrice,
        decimal? MaxUnitPrice, decimal? WeightedUnitPrice, DateTime? LatestDate);

    internal static InvoicePriceResult NormalizeInvoice(
        InvoicePriceInput invoice, IEnumerable<CreditPriceInput> credits, DateTime today)
    {
        var creditLines = credits.Where(credit => credit.Date.Date <= today.Date && credit.InvoiceLine == invoice.Line
                && SameCode(credit.InvoiceNo, invoice.DocNo))
            .Distinct().OrderBy(credit => credit.DocNo, StringComparer.Ordinal).ThenBy(credit => credit.Line).ToArray();
        if (!TryStandardQuantity(invoice.Qty, invoice.StdQty, invoice.Pack, invoice.PurchaseUom, invoice.StdUom, out var qty)
            || invoice.FxRate <= 0m || string.IsNullOrWhiteSpace(invoice.Currency))
        {
            return Exclude("Missing or inconsistent currency, FX, UOM or quantity");
        }
        if (creditLines.Any(credit => credit.Net < 0m || !SameCode(credit.Currency, invoice.Currency)
                || !SameCode(credit.Vendor, invoice.Vendor))
            || creditLines.Select(credit => (credit.DocNo.ToUpperInvariant(), credit.Line)).Distinct().Count() != creditLines.Length)
        {
            return Exclude("Conflicting credit note evidence");
        }

        var net = invoice.Net - creditLines.Sum(credit => credit.Net);
        if (net <= 0m)
        {
            return Exclude(net == 0m ? "Zero net or fully credited" : "Negative net or over-credit");
        }

        return new InvoicePriceResult(invoice, qty, net * invoice.FxRate,
            PoPriceNormalizationCalc.ComputeLocalUnitPrice(net, invoice.FxRate, qty), creditLines, null);

        InvoicePriceResult Exclude(string reason) => new(invoice, null, null, null, creditLines, reason);
    }

    internal static PriceMetrics SummarizePrices(IEnumerable<InvoicePriceResult> prices)
    {
        var ordered = prices.Where(price => price.LocalUnitPrice.HasValue)
            .OrderByDescending(price => price.Invoice.Date)
            .ThenByDescending(price => price.Invoice.DocNo, StringComparer.Ordinal)
            .ThenByDescending(price => price.Invoice.Line).ToArray();
        if (ordered.Length == 0)
        {
            return new PriceMetrics(0, null, null, null, null, null, null);
        }

        return new PriceMetrics(ordered.Length, ordered[0].LocalUnitPrice, ordered.ElementAtOrDefault(1)?.LocalUnitPrice,
            ordered.Min(price => price.LocalUnitPrice), ordered.Max(price => price.LocalUnitPrice),
            PoPriceNormalizationCalc.ComputeUnitPrice(ordered.Sum(price => price.LocalSpend.GetValueOrDefault()),
                ordered.Sum(price => price.StdQuantity.GetValueOrDefault())),
            ordered[0].Invoice.Date);
    }

    internal static bool TryStandardQuantity(
        decimal quantity, decimal persistedStdQuantity, decimal pack, string? purchaseUom, string? stdUom,
        out decimal stdQuantity)
    {
        stdQuantity = 0m;
        if (quantity <= 0m || persistedStdQuantity < 0m || pack < 0m
            || string.IsNullOrWhiteSpace(purchaseUom) || string.IsNullOrWhiteSpace(stdUom))
        {
            return false;
        }
        var equalUom = SameCode(purchaseUom, stdUom);
        if ((equalUom && pack != 0m && pack != 1m) || (!equalUom && pack <= 0m))
        {
            return false;
        }
        var computed = PoOrderCalc.ComputeStdQty(quantity, equalUom ? 1m : pack);
        if (computed <= 0m || (persistedStdQuantity > 0m && PoOrderCalc.RoundQty(persistedStdQuantity) != computed))
        {
            return false;
        }

        stdQuantity = computed;
        return true;
    }

    internal sealed record OfferEvidence(
        long Id, string SupplierKey, decimal? Total, decimal? UnitPrice, DateTime? ExpectedDate, string? Exclusion)
    {
        public bool Eligible => Exclusion is null && Total > 0m && UnitPrice > 0m;
    }

    internal sealed record ListedPriceInput(
        long Id, string SupplierKey, decimal? Price, string? Currency, string? PurchaseUom,
        string? StdUom, decimal Pack, int? LeadDays, DateTime? ChangedAt);

    internal sealed record OfferComparison(int EligibleSuppliers, decimal? LowestTotal, decimal? Savings, decimal? PriceScore);

    internal static OfferEvidence EvaluateRfqOffer(
        PoSourcingOfferEvaluation offer, string supplierKey, DateTime? expiry, bool supplierActive,
        DateTime? required, DateTime today)
    {
        var eta = offer.EstimatedDeliveryDate?.Date ?? EstimateArrival(today, offer.LeadTimeDays);
        var exclusion = !supplierActive || !offer.IsQuoteActive || offer.IsNoQuote ? "Supplier or quote inactive"
            : offer.IsExpired || expiry is null || expiry.Value.Date < today.Date ? "Expired or unverified quote validity"
            : !offer.IsComparable || offer.IsZeroPriceOffer || offer.NormalizedComparableLandedTotal <= 0m
                ? offer.NonComparableReason ?? "No positive comparable total"
            : offer.HasMoqWarning ? "Below quoted minimum order quantity"
            : RequiredDateExclusion(required, eta);
        return new OfferEvidence(offer.QuoteLineId, supplierKey, offer.NormalizedComparableLandedTotal,
            offer.NormalizedBaseUnitCost, eta, exclusion);
    }

    internal static OfferEvidence EvaluateListedOffer(
        ListedPriceInput listed, string? comparisonCurrency, decimal requestedStdQuantity, DateTime? required, DateTime today)
    {
        var eta = EstimateArrival(today, listed.LeadDays);
        decimal? unitPrice = TryStandardQuantity(1m, 0m, listed.Pack, listed.PurchaseUom, listed.StdUom, out var qty)
            ? PoPriceNormalizationCalc.ComputeUnitPrice(listed.Price.GetValueOrDefault(), qty)
            : null;
        var total = unitPrice is > 0m && requestedStdQuantity > 0m
            ? PoOrderCalc.RoundMoney(unitPrice.Value * requestedStdQuantity)
            : (decimal?)null;
        var exclusion = total is null or <= 0m ? "No positive price or known conversion"
            : !SameCode(listed.Currency, comparisonCurrency) ? "Different or unspecified comparison currency"
            : listed.ChangedAt is not DateTime updated || (today.Date - updated.Date).Days is < 0 or > 90
                ? "Stale or undated listed price"
            : RequiredDateExclusion(required, eta);
        return new OfferEvidence(listed.Id, listed.SupplierKey, total, unitPrice, eta, exclusion);
    }

    internal static OfferComparison CompareOffers(IEnumerable<OfferEvidence> offers, long? selectedOfferId)
    {
        var eligible = offers.Where(offer => offer.Eligible).ToArray();
        var supplierCount = eligible.Select(offer => offer.SupplierKey).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var bestTotal = eligible.Min(offer => offer.Total);
        var selected = eligible.FirstOrDefault(offer => offer.Id == selectedOfferId);
        if (supplierCount < 2 || selected is null)
        {
            return new OfferComparison(supplierCount, bestTotal, null, null);
        }
        var bestUnitPrice = eligible.Min(offer => offer.UnitPrice)!.Value;
        return new OfferComparison(supplierCount, bestTotal, selected.Total - bestTotal,
            Percent(bestUnitPrice, selected.UnitPrice!.Value));
    }

    internal enum EvidenceState
    {
        Available, NoData, NotApplicable, Restricted, Incomplete, Unavailable
    }

    internal readonly record struct Evidence(EvidenceState State, decimal? Value = null, int Samples = 0)
    {
        public static Evidence Available(decimal value, int samples) => new(EvidenceState.Available, value, samples);
        public bool Supported => State == EvidenceState.Available && Value is >= 0m and <= 100m;
        public bool BlocksScore => State is EvidenceState.Restricted or EvidenceState.Incomplete or EvidenceState.Unavailable;
    }

    internal sealed record ScoreComponent(string Name, int Weight, decimal Value, int Samples);
    internal sealed record AdvisoryScore(decimal? Value, string? Grade, IReadOnlyList<ScoreComponent> Components, string? Reason);

    internal static AdvisoryScore ScoreReliability(Evidence otif, int distinctOrders, Evidence quality, Evidence returns)
    {
        if (otif.BlocksScore || quality.BlocksScore)
        {
            return Suppress("Delivery or quality evidence unavailable");
        }
        if (!otif.Supported || otif.Samples < 5 || distinctOrders < 3)
        {
            return Suppress("Insufficient delivery evidence");
        }
        if (quality.Supported && quality.Samples >= 5)
        {
            return Score([Component("Delivery", 30, otif), Component("Quality", 25, quality)]);
        }
        if (returns.BlocksScore)
        {
            return Suppress("Return evidence unavailable");
        }
        return returns.Supported && returns.Samples >= 5
            ? Score([Component("Delivery", 30, otif), Component("Returns", 10, returns)])
            : Suppress("Insufficient quality or return evidence");
    }

    internal static AdvisoryScore ScorePurchaseFit(AdvisoryScore reliability, Evidence price, Evidence lead, Evidence terms)
    {
        if (!reliability.Value.HasValue)
        {
            return reliability;
        }
        if (price.BlocksScore || lead.BlocksScore || terms.BlocksScore)
        {
            return Suppress("Commercial evidence unavailable");
        }
        if (!price.Supported || price.Samples < 2)
        {
            return Suppress("At least two eligible suppliers are required");
        }
        var components = new List<ScoreComponent>(reliability.Components) { Component("Price", 20, price) };
        if (lead.Supported)
        {
            components.Add(Component("Lead time", 10, lead));
        }
        if (terms.Supported)
        {
            components.Add(Component("Terms", 5, terms));
        }
        return Score(components);
    }

    private static AdvisoryScore Score(IReadOnlyList<ScoreComponent> components)
    {
        var value = PoOrderCalc.RoundMoney(components.Sum(component => component.Weight * component.Value)
            / components.Sum(component => component.Weight));
        var grade = value switch
        {
            >= 90m => "A",
            >= 80m => "B",
            >= 70m => "C",
            >= 60m => "D",
            _ => "E"
        };
        return new AdvisoryScore(value, grade, components, null);
    }

    private static AdvisoryScore Suppress(string reason) => new(null, null, [], reason);

    private static ScoreComponent Component(string name, int weight, Evidence evidence) =>
        new(name, weight, evidence.Value!.Value, evidence.Samples);

    private static string? RequiredDateExclusion(DateTime? required, DateTime? eta) =>
        required is not DateTime date ? null
        : eta is null ? "Unknown expected date"
        : eta.Value.Date > date.Date ? "Expected after the required date"
        : null;

    private static DateTime? EstimateArrival(DateTime today, int? days) =>
        days is int lead && lead >= 0 && lead <= (DateTime.MaxValue.Date - today.Date).Days
            ? today.Date.AddDays(lead)
            : null;

    private static bool InRange(DateTime date, DateTime from, DateTime through) =>
        date.Date >= from.Date && date.Date <= through.Date;

    internal static bool SameCode(string? left, string? right) =>
        !string.IsNullOrWhiteSpace(left) && !string.IsNullOrWhiteSpace(right)
        && string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);

    private static decimal? Percent(decimal numerator, decimal denominator) =>
        denominator > 0m ? 100m * numerator / denominator : null;
}
