using ErpWeb.Core.Inventory;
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
        var invoiceExists = await db.SaInvoices.AsNoTracking().AnyAsync(x =>
            x.CompanyCode == scope.CompanyCode && x.BranchCode == scope.BranchCode && x.InvNo == no,
            cancellationToken);
        if (!invoiceExists)
            throw new InvalidOperationException($"Invoice '{no}' was not found in the current branch.");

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
        var deliveryOwners = await SalesCostEvidence.ReadDeliveryOwnersAsync(
            db, scope.CompanyCode, scope.BranchCode,
            lines.Where(x => x.LinkDo).Select(x => x.DoNo).Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), cancellationToken);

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
            var resolved = SalesCostEvidence.IsComplete(
                line.LinkDo, line.ICode, line.StdQty, ownerNo, line.DoLine,
                shippedQty, matches.Length, deliveryOwners);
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
            result.All(x => x.IsResolved),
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

    internal static async Task<IReadOnlyDictionary<(string DeliveryNo, int Line), DeliveryOwner>> ReadDeliveryOwnersAsync(
        AppDbContext db, string company, string branch, string[] deliveryNos, CancellationToken cancellationToken)
    {
        if (deliveryNos.Length == 0)
            return new Dictionary<(string, int), DeliveryOwner>();
        var owners = await db.SaDoDetails.AsNoTracking()
            .Where(x => x.CompanyCode == company && x.BranchCode == branch && deliveryNos.Contains(x.DoNo))
            .Select(x => new DeliveryOwner(x.DoNo, x.Line, x.ICode, x.StdQty, x.StockControl))
            .ToListAsync(cancellationToken);
        return owners.Where(x => !string.IsNullOrWhiteSpace(x.DeliveryNo))
            .GroupBy(x => (x.DeliveryNo.Trim().ToUpperInvariant(), x.Line))
            .Where(x => x.Count() == 1)
            .ToDictionary(x => x.Key, x => x.Single());
    }

    internal static bool IsComplete(
        bool linkedDelivery, string? itemCode, decimal invoiceQty, string? ownerNo, int? ownerLine,
        decimal valuedQty, int factCount, IReadOnlyDictionary<(string DeliveryNo, int Line), DeliveryOwner> owners)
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
                || invoiceQty - owner.BaseQty > QuantityTolerance)
                return false;
            expectedQty = owner.BaseQty;
        }
        return Math.Abs(valuedQty - expectedQty) <= QuantityTolerance;
    }
}
