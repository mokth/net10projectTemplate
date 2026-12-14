using ErpWeb.Core.Inventory;
using ErpWeb.Core.Sales;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.StockLedger;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.StockLedger;

public sealed record StockAsOfValuationRow(
    string ItemCode,
    string BaseUom,
    decimal BaseQty,
    decimal InventoryValue,
    decimal AverageUnitCost);

/// <summary>COGS is zero when the line's valuation evidence is incomplete; check IsResolved.</summary>
public sealed record SalesInvoiceCogsLine(
    int InvoiceLine,
    string ItemCode,
    bool LinkDo,
    string ValuationOwnerType,
    string ValuationOwnerNo,
    decimal Cogs,
    bool IsResolved);

/// <summary>TotalCogs includes resolved lines only; check IsFullyResolved before treating it as final.</summary>
public sealed record SalesInvoiceCogsResult(
    string InvoiceNo,
    decimal TotalCogs,
    bool IsFullyResolved,
    IReadOnlyList<SalesInvoiceCogsLine> Lines);

public interface IStockValuationQueryService
{
    Task<IReadOnlyList<StockAsOfValuationRow>> GetAsOfAsync(
        DateTime asOf,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the invoice's gross outbound cost before customer stock returns.
    /// </summary>
    /// <remarks>
    /// The cost uses current resolved valuation evidence and may change after supported replay.
    /// Use the gross-profit inquiry for cost net of matched returns. Check IsFullyResolved
    /// before treating the returned total as final.
    /// </remarks>
    Task<SalesInvoiceCogsResult> GetInvoiceCogsAsync(
        string invoiceNo,
        CancellationToken cancellationToken = default);
}

public sealed class StockValuationQueryService : IStockValuationQueryService
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IInventoryTenantContext _tenant;

    public StockValuationQueryService(
        IDbContextFactory<AppDbContext> dbFactory,
        IInventoryTenantContext tenant)
    {
        _dbFactory = dbFactory;
        _tenant = tenant;
    }

    public async Task<IReadOnlyList<StockAsOfValuationRow>> GetAsOfAsync(
        DateTime asOf,
        CancellationToken cancellationToken = default)
    {
        var scope = _tenant.TryBranchScope()
                    ?? throw new InvalidOperationException("A trusted company/branch scope is required.");
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        if (await StockValuationEpochGuard.HasUnresolvedCrossEpochAsync(
                db, scope.CompanyCode, scope.BranchCode!, cancellationToken))
            throw new StockLedgerException(new(StockLedgerErrorCodes.LedgerMismatch,
                StockValuationEpochGuard.UnresolvedMessage));
        var exclusiveEnd = asOf.Date.AddDays(1);
        var facts = await db.StockValuationFacts.AsNoTracking()
            .Where(x => x.CompanyCode == scope.CompanyCode
                        && x.BranchCode == scope.BranchCode
                        && x.EffectiveAt < exclusiveEnd
                        && x.StockPosting!.SealedAtUtc != null)
            .Select(x => new { x.ItemCode, x.BaseUom, x.Direction, x.BaseQty, x.CostAmount })
            .ToListAsync(cancellationToken);

        return facts.GroupBy(x => new { x.ItemCode, x.BaseUom })
            .Select(x =>
            {
                var qty = x.Sum(y => y.BaseQty * y.Direction);
                var value = x.Sum(y => y.CostAmount * y.Direction);
                return new StockAsOfValuationRow(
                    x.Key.ItemCode,
                    x.Key.BaseUom,
                    qty,
                    value,
                    qty == 0m ? 0m : decimal.Round(value / qty, 6, MidpointRounding.AwayFromZero));
            })
            .Where(x => x.BaseQty != 0m || x.InventoryValue != 0m)
            .OrderBy(x => x.ItemCode, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public async Task<SalesInvoiceCogsResult> GetInvoiceCogsAsync(
        string invoiceNo,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(invoiceNo))
            throw new ArgumentException("Invoice number is required.", nameof(invoiceNo));
        var scope = _tenant.TryBranchScope()
                    ?? throw new InvalidOperationException("A trusted company/branch scope is required.");
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var no = invoiceNo.Trim();
        var invoice = await db.SaInvoices.AsNoTracking()
            .Where(x => x.CompanyCode == scope.CompanyCode && x.BranchCode == scope.BranchCode && x.InvNo == no)
            .Select(x => new { x.Status, x.DeletedAtUtc })
            .SingleOrDefaultAsync(cancellationToken);
        if (invoice is null)
            throw new InvalidOperationException($"Invoice '{no}' was not found in the current branch.");
        var invoiceActivePosted = invoice.DeletedAtUtc is null
            && string.Equals(invoice.Status, SaInvoiceStatuses.Posted, StringComparison.OrdinalIgnoreCase);

        var lines = await db.SaInvoiceDetails.AsNoTracking()
            .Where(x => x.CompanyCode == scope.CompanyCode
                        && x.BranchCode == scope.BranchCode
                        && x.InvNo == no
                        && x.StockControl
                        && x.StdQty > 0m)
            .OrderBy(x => x.Line)
            .Select(x => new
            {
                x.Line, x.ICode, x.StdQty, x.LinkDo, x.DoNo, x.DoLine
            })
            .ToListAsync(cancellationToken);

        // Do not attribute sealed facts to an invoice while their ledger epoch is ambiguous.
        var unresolvedEpoch = lines.Count > 0 && await StockValuationEpochGuard.HasUnresolvedCrossEpochAsync(
            db, scope.CompanyCode, scope.BranchCode!, cancellationToken);

        var ownerNos = lines.Select(x => x.LinkDo ? x.DoNo : no)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var facts = ownerNos.Length == 0
            ? []
            : await db.StockValuationFacts.AsNoTracking()
                .Where(x => x.CompanyCode == scope.CompanyCode
                            && x.BranchCode == scope.BranchCode
                            && x.Direction == -1
                            && x.BaseQty > 0m
                            && x.ValuationStatus == StockValuationStatuses.Valued
                            && ownerNos.Contains(x.SourceDocumentNo)
                            && !db.StockValuationFacts.Any(r => r.ReversesValuationFactId == x.Id)
                            && x.StockPosting!.SealedAtUtc != null)
                .Select(x => new
                {
                    x.SourceDocumentType, x.SourceDocumentNo, x.SourceDocumentLine,
                    x.ItemCode, x.BaseQty, x.CostAmount
                })
                .ToListAsync(cancellationToken);
        var linkedDoNos = lines.Where(x => x.LinkDo).Select(x => x.DoNo)
            .Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var deliveryOwners = await SalesCostEvidence.ReadDeliveryOwnersAsync(
            db, scope.CompanyCode, scope.BranchCode, linkedDoNos, cancellationToken);
        var deliveryBillings = await SalesCostEvidence.ReadPostedDeliveryBillingsAsync(
            db, scope.CompanyCode, scope.BranchCode, linkedDoNos, cancellationToken);

        var result = new List<SalesInvoiceCogsLine>();
        foreach (var line in lines)
        {
            var ownerType = line.LinkDo ? "SA_DO" : "SA_INVOICE";
            var ownerNo = line.LinkDo ? line.DoNo.Trim() : no;
            var ownerLine = line.LinkDo ? line.DoLine?.ToString() : line.Line.ToString();
            // A sales line is resolved only by its exact valuation owner and source line.
            // Same-document/item facts are deliberately not a fallback: under split costing they
            // may belong to another line, and aggregating them would manufacture COGS.
            var matches = ownerLine is null
                ? []
                : facts.Where(x =>
                        string.Equals(x.SourceDocumentType, ownerType, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(x.SourceDocumentNo, ownerNo, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(x.SourceDocumentLine, ownerLine, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(x.ItemCode, line.ICode, StringComparison.OrdinalIgnoreCase))
                    .ToArray();

            var totalCost = matches.Sum(x => x.CostAmount);
            var shippedQty = matches.Sum(x => x.BaseQty);
            var resolved = invoiceActivePosted && !unresolvedEpoch && SalesCostEvidence.IsComplete(
                line.LinkDo, line.ICode, line.StdQty, ownerNo, line.DoLine,
                shippedQty, matches.Length, deliveryOwners, deliveryBillings);
            var lineCogs = !resolved ? 0m
                : line.LinkDo && shippedQty > 0.0000005m && line.StdQty < shippedQty - 0.0000005m
                ? decimal.Round(totalCost * (line.StdQty / shippedQty), 6, MidpointRounding.AwayFromZero)
                : totalCost;

            result.Add(new SalesInvoiceCogsLine(
                line.Line,
                line.ICode ?? string.Empty,
                line.LinkDo,
                ownerType,
                ownerNo,
                lineCogs,
                resolved));
        }

        return new SalesInvoiceCogsResult(
            no,
            result.Sum(x => x.Cogs),
            invoiceActivePosted && result.All(x => x.IsResolved),
            result);
    }
}

// A partial invoice can use a share of a delivery's cost only when the entire delivery line's
// quantity is represented by active valuation facts. Comparing only to the invoice quantity
// would incorrectly resolve two partial invoices from the same incomplete evidence.
internal static class SalesCostEvidence
{
    private const decimal QuantityTolerance = 0.0000005m;

    internal sealed record DeliveryOwner(string DeliveryNo, int Line, string? ItemCode, decimal BaseQty, bool StockControl);
    internal sealed record DeliveryBilling(decimal BaseQty, string? ItemCode, bool IsValid);
    internal sealed record DeliveryBillings(
        IReadOnlyDictionary<(string DeliveryNo, int Line), DeliveryBilling> Lines,
        IReadOnlySet<string> DeliveriesWithUnknownLines);

    internal static async Task<IReadOnlyDictionary<(string DeliveryNo, int Line), DeliveryOwner>> ReadDeliveryOwnersAsync(
        AppDbContext db, string company, string branch, string[] deliveryNos, CancellationToken cancellationToken)
    {
        if (deliveryNos.Length == 0)
            return new Dictionary<(string, int), DeliveryOwner>();
        // A force-closed delivery retains its posted shipment; a NEW delivery
        // cannot own an active Sales cost even if stale valuation facts remain.
        var owners = await (
            from detail in db.SaDoDetails.AsNoTracking()
            join delivery in db.SaDos.AsNoTracking()
                on new { detail.CompanyCode, detail.BranchCode, detail.DoNo }
                equals new { delivery.CompanyCode, delivery.BranchCode, delivery.DoNo }
            where detail.CompanyCode == company && detail.BranchCode == branch
                && deliveryNos.Contains(detail.DoNo)
                && delivery.DeletedAtUtc == null
                && (delivery.Status == SaDoStatuses.Posted || delivery.Status == SaDoStatuses.Closed)
            select new DeliveryOwner(detail.DoNo, detail.Line, detail.ICode, detail.StdQty, detail.StockControl))
            .ToListAsync(cancellationToken);
        return owners.Where(x => !string.IsNullOrWhiteSpace(x.DeliveryNo))
            .GroupBy(x => (x.DeliveryNo.Trim().ToUpperInvariant(), x.Line))
            .Where(x => x.Count() == 1)
            .ToDictionary(x => x.Key, x => x.Single());
    }

    internal static async Task<DeliveryBillings> ReadPostedDeliveryBillingsAsync(
        AppDbContext db, string company, string branch, string[] deliveryNos, CancellationToken cancellationToken)
    {
        var names = deliveryNos.Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim().ToUpperInvariant()).Distinct(StringComparer.Ordinal).ToArray();
        if (names.Length == 0)
            return new DeliveryBillings(new Dictionary<(string, int), DeliveryBilling>(), new HashSet<string>());

        // Invoice-date and item filters on the inquiry must not hide another
        // posted invoice billed against the same delivery line.
        var rows = await (
            from detail in db.SaInvoiceDetails.AsNoTracking()
            join invoice in db.SaInvoices.AsNoTracking()
                on new { detail.CompanyCode, detail.BranchCode, detail.InvNo }
                equals new { invoice.CompanyCode, invoice.BranchCode, invoice.InvNo }
            where detail.CompanyCode == company && detail.BranchCode == branch
                && detail.LinkDo && names.Contains(detail.DoNo.Trim().ToUpper())
                && invoice.DeletedAtUtc == null
                && invoice.Status == "POSTED"
            select new { detail.DoNo, detail.DoLine, detail.ICode, detail.StdQty, detail.StockControl })
            .ToListAsync(cancellationToken);
        var unknownLines = rows.Where(x => x.DoLine is not > 0)
            .Select(x => x.DoNo.Trim().ToUpperInvariant()).ToHashSet(StringComparer.Ordinal);
        var lines = rows.Where(x => x.DoLine is > 0)
            .GroupBy(x => (x.DoNo.Trim().ToUpperInvariant(), (int)x.DoLine!.Value))
            .ToDictionary(g => g.Key, g =>
            {
                var items = g.Where(x => !string.IsNullOrWhiteSpace(x.ICode))
                    .Select(x => x.ICode!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var valid = items.Length == 1 && g.All(x => x.StockControl
                    && !string.IsNullOrWhiteSpace(x.ICode) && x.StdQty > QuantityTolerance);
                return new DeliveryBilling(g.Sum(x => x.StdQty), items.Length == 1 ? items[0] : null, valid);
            });
        return new DeliveryBillings(lines, unknownLines);
    }

    internal static bool IsWithinPostedBilling(
        bool linkedDelivery, string? itemCode, string? ownerNo, int? ownerLine, decimal availableQty,
        DeliveryBillings billings)
    {
        if (!linkedDelivery)
            return true;
        if (string.IsNullOrWhiteSpace(ownerNo) || ownerLine is not > 0 || availableQty <= QuantityTolerance)
            return false;
        var delivery = ownerNo.Trim().ToUpperInvariant();
        if (billings.DeliveriesWithUnknownLines.Contains(delivery))
            return false;
        return !billings.Lines.TryGetValue((delivery, ownerLine.Value), out var billing)
            || billing.IsValid && string.Equals(itemCode, billing.ItemCode, StringComparison.OrdinalIgnoreCase)
                && billing.BaseQty - availableQty <= QuantityTolerance;
    }

    internal static bool IsComplete(
        bool linkedDelivery, string? itemCode, decimal invoiceQty, string? ownerNo, int? ownerLine,
        decimal valuedQty, int factCount, IReadOnlyDictionary<(string DeliveryNo, int Line), DeliveryOwner> owners,
        DeliveryBillings billings)
    {
        if (factCount == 0 || invoiceQty <= QuantityTolerance || valuedQty <= QuantityTolerance)
            return false;
        var expectedQty = invoiceQty;
        if (linkedDelivery)
        {
            if (string.IsNullOrWhiteSpace(ownerNo) || ownerLine is not > 0
                || !owners.TryGetValue((ownerNo.Trim().ToUpperInvariant(), ownerLine.Value), out var owner)
                || !owner.StockControl || owner.BaseQty <= QuantityTolerance
                || !string.Equals(itemCode, owner.ItemCode, StringComparison.OrdinalIgnoreCase)
                || invoiceQty - owner.BaseQty > QuantityTolerance
                || !IsWithinPostedBilling(true, itemCode, ownerNo, ownerLine, owner.BaseQty, billings))
                return false;
            expectedQty = owner.BaseQty;
        }
        return Math.Abs(valuedQty - expectedQty) <= QuantityTolerance;
    }
}
