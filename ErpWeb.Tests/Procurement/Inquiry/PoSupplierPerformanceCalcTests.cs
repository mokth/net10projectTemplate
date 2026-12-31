using ErpWeb.Core.Purchase;
using static ErpWeb.Core.Purchase.PoSupplierPerformanceCalc;

namespace ErpWeb.Tests.Procurement.Inquiry;

[Trait(TestCategories.Name, TestCategories.Purchase)]
public sealed class PoSupplierPerformanceCalcTests
{
    private static readonly DateTime Today = new(2026, 12, 16);
    private static readonly DateTime Due = new(2026, 12, 10);

    [Fact]
    public void Partial_lots_count_once_and_late_completion_stays_late_after_becoming_in_full()
    {
        var firstLot = new PoDeliveryPerformanceCalc.ReceiptMovement(12, Due.AddDays(-1), 1, 1, 30);
        var secondLot = new PoDeliveryPerformanceCalc.ReceiptMovement(12, Due.AddDays(-1), 2, 2, 30);
        var lateLot = new PoDeliveryPerformanceCalc.ReceiptMovement(13, Due.AddDays(5), 1, 3, 40);
        var result = AnalyzeDelivery(new("PO1", Due, 100, 100, 0, 0), [lateLot, firstLot, secondLot, firstLot], 0, Today);
        var metrics = SummarizeDelivery([result], Due.AddDays(-2), Today, Today);

        Assert.True(result.Reconciled);
        Assert.Equal(Due.AddDays(-1), result.Walk.FirstGrnDate);
        Assert.Equal(Due.AddDays(5), result.Walk.FullyReceivedDate);
        Assert.Equal(60m, result.Walk.OnTimeReceivedQty);
        Assert.Equal(5, result.CompletionDaysLate);
        Assert.Equal(0m, metrics.OtifPercent);
        Assert.Equal(100m, metrics.InFullPercent);
    }

    [Fact]
    public void Due_population_excludes_unfinished_due_today_future_undated_and_disputed_lines()
    {
        var onTime = Delivery("PO1", Due, Due);
        var onTime2 = Delivery("PO2", Due, Due.AddDays(-1));
        var late = Delivery("PO3", Due, Due.AddDays(1));
        var overdue = Delivery("PO4", Due, null);
        var future = Delivery("PO5", Today.AddDays(1), null);
        var dueToday = Delivery("PO6", Today, null);
        var undated = Delivery("PO7", null, null);
        var inconsistent = AnalyzeDelivery(new("PO8", Due, 100, 100, 0, 0), [], 0, Today);

        var result = SummarizeDelivery(
            [onTime, onTime2, late, overdue, future, dueToday, undated, inconsistent],
            Due.AddDays(-1), Today, Today);

        Assert.False(inconsistent.Reconciled);
        Assert.Equal(4, result.DueLines);
        Assert.Equal(4, result.DistinctOrders);
        Assert.Equal(2, result.OnTimeLines);
        Assert.Equal(3, result.CompletedLines);
        Assert.Equal(3, result.InFullLines);
        Assert.Equal(50m, result.OtifPercent);
        Assert.Equal(66.67m, decimal.Round(result.CompletedOnTimePercent!.Value, 2));
        Assert.Equal(75m, result.InFullPercent);
    }

    [Fact]
    public void Return_reopens_the_balance_without_erasing_on_time_completion()
    {
        var receipt = new PoDeliveryPerformanceCalc.ReceiptMovement(1, Due, 1, 1, 100);
        var line = AnalyzeDelivery(new("PO1", Due, 100, 100, 10, 10), [receipt], 10, Today);
        var result = SummarizeDelivery([line], Due, Today, Today);

        Assert.True(line.Reconciled);
        Assert.Equal(90m, line.NetReceived);
        Assert.Equal(100m, result.OtifPercent);
        Assert.Equal(0m, result.InFullPercent);
    }

    [Fact]
    public void Return_incidence_counts_distinct_lines_and_documents()
    {
        ReceiptEvent[] grns = [.. Enumerable.Range(1, 5).Select(line => new ReceiptEvent(new("PO1", 1, (short)line), Due))];
        ReturnEvent[] returns =
        [
            new(new("PO1", 1, 1), 101, Due.AddDays(1)),
            new(new("PO1", 1, 1), 101, Due.AddDays(1)),
            new(new("PO1", 1, 1), 102, Due.AddDays(2)),
            new(new("PO1", 1, 2), 103, Today.AddDays(1))
        ];

        var result = SummarizeReturns(grns, returns, Due, Today, Today);

        Assert.Equal(5, result.ReceiptLines);
        Assert.Equal(1, result.ReturnedLines);
        Assert.Equal(2, result.DocumentsInRange);
        Assert.Equal(20m, result.IncidencePercent);
        Assert.Null(SummarizeReturns([], [], Due, Today, Today).IncidencePercent);
        var incompatible = SummarizeReturns(grns, [new(new("PO1", 1, 1), 101, Due.AddDays(-1))], Due, Today, Today);
        Assert.False(incompatible.Reconciled);
        Assert.Null(incompatible.IncidencePercent);
    }

    [Fact]
    public void Invoice_price_uses_one_credit_adjustment_and_weights_by_standard_quantity()
    {
        var invoice = new InvoicePriceInput("INV1", 1, Due, "SUP", "MYR", "BAG", "KG", 2, 10, 5, 1, 120);
        var credit = new CreditPriceInput("CN1", 1, "INV1", 1, Today, "SUP", "MYR", 20);
        var first = NormalizeInvoice(invoice, [credit, credit], Today);
        var second = NormalizeInvoice(invoice with { DocNo = "INV2", Qty = 6, StdQty = 30, Net = 360 }, [], Today);
        var prices = SummarizePrices([first, second]);

        Assert.Equal(10m, first.LocalUnitPrice);
        Assert.Equal(12m, prices.LatestUnitPrice);
        Assert.Equal(10m, prices.PriorUnitPrice);
        Assert.Equal(11.50m, prices.WeightedUnitPrice);
        Assert.Equal(11.50m, decimal.Round(prices.WeightedUnitPrice!.Value, 2));
        Assert.Equal(12m, NormalizeInvoice(invoice, [], Today).LocalUnitPrice);
        Assert.Equal(12m, NormalizeInvoice(invoice, [credit with { Date = Today.AddDays(1) }], Today).LocalUnitPrice);
        Assert.Equal(12m, NormalizeInvoice(invoice, [credit with { InvoiceLine = 2 }], Today).LocalUnitPrice);
        Assert.Null(NormalizeInvoice(invoice, [credit with { Net = 120 }], Today).LocalUnitPrice);
        Assert.Null(NormalizeInvoice(invoice, [credit with { Net = 121 }], Today).LocalUnitPrice);
        Assert.Null(NormalizeInvoice(invoice, [credit with { Currency = "USD" }], Today).LocalUnitPrice);
        Assert.Null(NormalizeInvoice(invoice with { FxRate = 0 }, [], Today).LocalUnitPrice);
        Assert.Null(NormalizeInvoice(invoice with { StdQty = 11 }, [], Today).LocalUnitPrice);
    }

    [Fact]
    public void Rfq_savings_exclude_late_moq_ineligible_and_unverified_offers()
    {
        var required = Today.AddDays(5);
        OfferEvidence Evaluate(long id, decimal total, DateTime? expiry, int lead, bool moq = false, bool supplierActive = true) =>
            EvaluateRfqOffer(new()
            {
                QuoteLineId = id,
                SourcingSupplierId = id,
                IsQuoteActive = true,
                IsComparable = true,
                NormalizedComparableLandedTotal = total,
                NormalizedBaseUnitCost = total / 1000,
                LeadTimeDays = lead,
                HasMoqWarning = moq
            }, $"SUP{id}", expiry, supplierActive, required, Today);

        var chosen = Evaluate(1, 12500, Today, 4);
        var better = Evaluate(2, 12200, Today, 5);
        var late = Evaluate(3, 11500, Today, 6);
        var moq = Evaluate(4, 11000, Today, 4, moq: true);
        var unknownExpiry = Evaluate(5, 10500, null, 4);
        var withdrawn = Evaluate(6, 10000, Today, 4, supplierActive: false);

        var result = CompareOffers([chosen, better, late, moq, unknownExpiry, withdrawn], chosen.Id);
        Assert.Equal(2, result.EligibleSuppliers);
        Assert.Equal(12200m, result.LowestTotal);
        Assert.Equal(300m, result.Savings);
        Assert.Null(CompareOffers([chosen, late], chosen.Id).Savings);
        Assert.Null(CompareOffers([chosen, better, moq], moq.Id).Savings);
        Assert.Null(CompareOffers([chosen, chosen with { Id = 7 }], chosen.Id).Savings);
    }

    [Fact]
    public void Older_and_unconvertible_list_prices_remain_reference_only()
    {
        var listed = new ListedPriceInput(1, "SUP", 125m, "MYR", "BAG", "KG", 10m, 5, Today.AddDays(-90));
        var offer = EvaluateListedOffer(listed, "MYR", 1000m, Today.AddDays(5), Today);
        Assert.True(offer.Eligible);
        Assert.Equal(12500m, offer.Total);
        Assert.False(EvaluateListedOffer(listed with { ChangedAt = Today.AddDays(-91) }, "MYR", 1000, null, Today).Eligible);
        Assert.False(EvaluateListedOffer(listed with { Pack = 0 }, "MYR", 1000, null, Today).Eligible);
        Assert.False(EvaluateListedOffer(listed, "USD", 1000, null, Today).Eligible);
    }

    [Fact]
    public void Score_uses_quality_or_returns_and_refuses_restricted_or_insufficient_evidence()
    {
        var quality = Evidence.Available(100m, 5);
        var returns = Evidence.Available(80m, 5);
        var otif = Evidence.Available(90m, 10);
        var absent = new Evidence(EvidenceState.NotApplicable);

        var primary = ScoreReliability(otif, 3, quality, returns);
        Assert.Equal(94.55m, primary.Value);
        Assert.Equal("A", primary.Grade);
        Assert.DoesNotContain(primary.Components, component => component.Name == "Returns");
        var fallback = ScoreReliability(otif, 3, absent, returns);
        Assert.Equal(87.50m, fallback.Value);
        Assert.Equal("B", fallback.Grade);
        Assert.Null(ScoreReliability(otif, 3, new(EvidenceState.Restricted), returns).Value);
        Assert.Null(ScoreReliability(Evidence.Available(100m, 1), 1, quality, returns).Value);
        Assert.Null(ScoreReliability(otif, 3, absent, new(EvidenceState.NoData)).Value);
        Assert.Null(ScorePurchaseFit(primary, new(EvidenceState.NoData), absent, absent).Value);
        Assert.Null(ScorePurchaseFit(primary, Evidence.Available(100m, 2), absent, new(EvidenceState.Restricted)).Value);
        Assert.Equal("A", ScoreReliability(Evidence.Available(90m, 5), 3, Evidence.Available(90m, 5), returns).Grade);
        Assert.Equal("B", ScoreReliability(Evidence.Available(89.99m, 5), 3, Evidence.Available(89.99m, 5), returns).Grade);
    }

    private static DeliveryResult Delivery(string po, DateTime? due, DateTime? receipt)
    {
        var received = receipt.HasValue ? 100m : 0m;
        IEnumerable<PoDeliveryPerformanceCalc.ReceiptMovement> movements = receipt is DateTime date
            ? [new(12, date, 1, 1, received)]
            : [];
        return AnalyzeDelivery(new(po, due, 100, received, 0, 100 - received), movements, 0, Today);
    }
}
