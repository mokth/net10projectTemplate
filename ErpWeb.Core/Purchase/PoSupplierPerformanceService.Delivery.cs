using ErpWeb.Core.Inventory;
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
    private sealed record OrderFact(string No, short Release, string? Owner, string? Supplier, string? Name,
        string Status, DateTime? Date, string? Purpose, bool OneTime, byte[] Version);

    private sealed record OrderLineFact(OrderFact Order, short Line, string? Item, string? Type, bool Stock,
        bool KnownItem, bool OneTime, DateTime? Eta, decimal Ordered, decimal Received, decimal Returned,
        decimal Balance, decimal Pack, string? Uom, string? StdUom, decimal UnitPrice, string? Currency)
    {
        public PoLineKey Key => new(Clean(Order.No)!, Order.Release, Line);
        public bool Service => PoOrderCalc.IsServiceIType(Type);
    }

    private sealed record MovementFact(int Id, int BatchId, int BatchNo, short TrxLine, int Revision, int PostedCount,
        string TrxType, DateTime Date, string OrderNo, short Release, short Line, string? Item,
        decimal? Quantity, string? Uom, decimal? StandardQuantity, string? StandardUom,
        string? Remarks, OrderFact Order, bool Stock, string? OrderItem, string? OrderUom, string? OrderStdUom,
        decimal Pack)
    {
        public PoLineKey Key => new(Clean(OrderNo)!, Release, Line);
        public bool IsReturn => TrxType == IvTrxTypes.VendorReturn;
    }

    private async Task ReadOrderEvidenceAsync(AppDbContext db, PoSupplierPerformanceQuery query, Gate gate, Dataset data,
        CancellationToken ct)
    {
        var deliveryAllowed = gate.Read(DeliveryMenus);
        var returnsAllowed = gate.Read(ReturnMenus);
        var backlogAllowed = deliveryAllowed && returnsAllowed && gate.Read(MenuCodes.PurchaseOrderOutstanding);
        var pricesAllowed = gate.Cost(query, OrderPriceMenus);
        data.States[Delivery] = deliveryAllowed ? NoData : Restricted;
        data.States[Outstanding] = backlogAllowed ? NoData : Restricted;
        data.States[Returns] = returnsAllowed ? NoData : Restricted;
        data.States[LastOrderPrice] = pricesAllowed ? NoData : Restricted;
        if (!deliveryAllowed && !returnsAllowed && !pricesAllowed) return;

        var scoped = db.PoOrders.AsNoTracking().Where(order => order.CompanyCode == gate.Company && order.BranchCode == gate.Branch);
        var latest = scoped.GroupBy(order => order.PoNo).Select(group => new { No = group.Key, Rel = group.Max(order => order.PoRelNo) });
        var selected = from order in scoped
                       join revision in latest on new { No = order.PoNo, Rel = order.PoRelNo } equals revision
                       where order.VendCode != null && (query.Mode == PoSupplierPerformanceMode.ByItem || order.VendCode == query.SupplierCode)
                           && (query.ItemCode == null || order.Details.Any(line => line.ICode == query.ItemCode))
                       select order;

        var allLines = await BoundedAsync(from order in selected
            from line in order.Details
            join item in db.IvStockMasters.AsNoTracking()
                on new { order.CompanyCode, Code = line.ICode } equals new { item.CompanyCode, Code = (string?)item.ICode } into stockItems
            from item in stockItems.DefaultIfEmpty()
            orderby order.PoNo, order.PoRelNo, line.Line
            select new OrderLineFact(
                new OrderFact(order.PoNo, order.PoRelNo, order.CreatedBy, order.VendCode, order.VendName,
                    order.Status, order.PoDate, order.PoType, order.OneTime ?? false, order.RowVersion),
                line.Line, line.ICode, item == null ? null : item.IType, item != null && item.StockControl,
                item != null, line.OneTime ?? order.OneTime ?? false, line.EtaDate, line.PoPurQty, line.RecvQty,
                returnsAllowed ? line.ReturnQty : 0m, returnsAllowed ? line.BalanceQty : 0m,
                line.PackSz, line.PurchaseUom, line.StdUom,
                pricesAllowed ? line.PoUnitPrice : 0m, pricesAllowed ? line.CurCode : null), data, ct);

        var groups = allLines.Where(line => IsOrderCandidate(line.Order)).GroupBy(line => (line.Order.No, line.Order.Release)).ToArray();
        foreach (var group in groups)
        {
            var order = group.First().Order;
            if (PoStatusPolicy.IsGrPickable(Clean(order.Status)) || RequiresOrderApproval(order, gate))
                TrackApprovalKey(data, (Clean(order.No)!, order.Release));
        }
        var movements = deliveryAllowed || returnsAllowed
            ? await ReadOrderMovementsAsync(db, query, gate, data, returnsAllowed, allLines, ct)
            : [];
        var byLine = movements.ToLookup(movement => movement.Key);
        var analyses = new Dictionary<string, List<(OrderLineFact, DeliveryResult, string?)>>(StringComparer.Ordinal);
        var orderPrices = new Dictionary<string, List<OrderLineFact>>(StringComparer.Ordinal);

        foreach (var lines in groups)
        {
            var head = lines.First().Order;
            if (!await CanReadOrderAsync(db, gate, data, head, ct)) continue;
            var status = Clean(head.Status);
            var operational = status == PoOrderStatuses.Closed || PoStatusPolicy.IsGrPickable(status);
            var approvalVisible = !PoStatusPolicy.IsGrPickable(status) ||
                await CanUseReceiptCommitmentAsync(db, gate, data, head, ct);
            var forceClosed = status == PoOrderStatuses.Closed && returnsAllowed && PoStatusPolicy.IsForceClosed(
                new PoOrder
                {
                    Status = status,
                    Details = lines.Select(line => new PoOrderDetail { Line = line.Line, BalanceQty = line.Balance }).ToList()
                }, detail => lines.First(line => line.Line == detail.Line).Service);
            Candidate? candidate = null;
            foreach (var line in lines.Where(line => query.ItemCode is null || SameCode(line.Item, query.ItemCode)))
            {
                var historical = head.Date?.Date <= gate.Today;
                var purchasable = line.KnownItem && !line.Service && !line.OneTime && line.Ordered > 0m;
                if (pricesAllowed && historical && operational && approvalVisible && purchasable && line.UnitPrice > 0m)
                {
                    candidate ??= data.Supplier(head.Supplier!, head.Name);
                    Add(orderPrices, candidate.Key, line);
                }
                if (!deliveryAllowed) continue;

                candidate ??= data.Supplier(head.Supplier!, head.Name);
                var lineMovements = byLine[line.Key].ToArray();
                var receipts = lineMovements.Where(movement => !movement.IsReturn).ToArray();
                var returnMovements = lineMovements.Where(movement => movement.IsReturn).ToArray();
                var oneTime = query.Mode == PoSupplierPerformanceMode.BySupplier && line.OneTime && !line.Service;
                var issue = !historical ? "Unknown or future PO date"
                    : !operational ? "Order status is outside the delivery cohort"
                    : !approvalVisible ? "Receipt approval is unverified"
                    : line.Service ? "Service line"
                    : !purchasable && !oneTime ? "Unknown or unsupported item"
                    : forceClosed && line.Balance > 0m ? "Force-closed short"
                    : !oneTime && lineMovements.Any(movement => !MovementMatches(movement)) ? "Receipt or return units need verification"
                    : oneTime ? "Non-stock receipt history" : null;
                var balance = returnsAllowed ? line.Balance : PoOrderCalc.ComputeBalance(line.Ordered, line.Received, 0m);
                var result = AnalyzeDelivery(
                    new DeliveryInput(head.No, line.Eta, line.Ordered, line.Received, line.Returned, balance, forceClosed && balance > 0m),
                    receipts.Select(movement => new PoDeliveryPerformanceCalc.ReceiptMovement(movement.BatchNo, movement.Date,
                        movement.TrxLine, movement.Id, movement.Quantity.GetValueOrDefault())),
                    returnMovements.Sum(movement => PoOrderCalc.RoundQty(movement.Quantity.GetValueOrDefault())), gate.Today);
                if (!result.Reconciled && issue is null) issue = "Receipt or return quantities need verification";
                if (status == PoOrderStatuses.Closed && result.Walk.FullyReceivedDate is null && issue is null)
                    issue = "Closed without a verified full receipt";
                Add(analyses, candidate.Key, (line, result, issue));
                data.SourceVersions.Add($"PO/{head.No}/{head.Release}/{Convert.ToHexString(head.Version)}");
            }
        }

        foreach (var (key, lines) in analyses)
        {
            var candidate = data.Candidates[key];
            BuildDelivery(query, gate, data, candidate, lines, byLine, returnsAllowed, backlogAllowed);
        }
        foreach (var (key, prices) in orderPrices)
        {
            var row = prices.Where(line => line.Order.Date!.Value.Date >= query.DateFrom && line.Order.Date!.Value.Date <= query.DateTo)
                .OrderByDescending(line => line.Order.Date).ThenByDescending(line => line.Order.No, StringComparer.Ordinal)
                .ThenByDescending(line => line.Order.Release).ThenByDescending(line => line.Line).FirstOrDefault();
            if (row is null) continue;
            data.Candidates[key].Sections[LastOrderPrice] = new(Available,
                [new(OrderPrice, row.UnitPrice, row.Currency, Date: row.Order.Date)],
                [OrderRow(row, key, row.Order.Date, "Latest eligible order price", [OrderPrice]) with
                    { UnitPrice = row.UnitPrice, Currency = row.Currency, Quantity = row.Ordered }],
                PriceSources(query, OrderPriceMenus));
        }
        if (returnsAllowed) BuildReturns(query, gate, data, movements);
    }

    private async Task<List<MovementFact>> ReadOrderMovementsAsync(AppDbContext db, PoSupplierPerformanceQuery query, Gate gate,
        Dataset data, bool returnsAllowed, IReadOnlyList<OrderLineFact> lines, CancellationToken ct)
    {
        var latestKeys = lines.Select(line => line.Key).ToHashSet();
        var result = new List<MovementFact>();
        var before = gate.Today.AddDays(1);
        var movementQuery =
            from detail in db.IvTrxBatchDetails.AsNoTracking()
            join batch in db.IvTrxBatches.AsNoTracking() on detail.BatchId equals batch.Id
            join poLine in db.PoOrderDetails.AsNoTracking() on new
            {
                detail.CompanyCode, detail.BranchCode, No = detail.PoNo, detail.PoRelNo, Line = detail.PoLineNo
            } equals new { poLine.CompanyCode, poLine.BranchCode, No = (string?)poLine.PoNo, PoRelNo = (short?)poLine.PoRelNo, Line = (short?)poLine.Line }
            join stockItem in db.IvStockMasters.AsNoTracking()
                on new { poLine.CompanyCode, Code = poLine.ICode } equals new { stockItem.CompanyCode, Code = (string?)stockItem.ICode } into stockItems
            from stockItem in stockItems.DefaultIfEmpty()
            where detail.CompanyCode == gate.Company && detail.BranchCode == gate.Branch
                && batch.CompanyCode == gate.Company && batch.BranchCode == gate.Branch
                && batch.BatchStatus == IvBatchStatuses.Posted && batch.DeletedAtUtc == null
                && batch.TrxDtTime < before && detail.TrxType == batch.TrxType
                && (batch.TrxType == IvTrxTypes.GoodsReceive || batch.TrxType == IvTrxTypes.NonStockGoodsReceive
                    || (returnsAllowed && batch.TrxType == IvTrxTypes.VendorReturn))
                && (query.Mode == PoSupplierPerformanceMode.ByItem || poLine.Order.VendCode == query.SupplierCode)
                && (query.ItemCode == null || poLine.ICode == query.ItemCode)
            orderby batch.TrxDtTime, batch.Id, detail.TrxLineNo, detail.Id
            select new MovementFact(detail.Id, batch.Id, batch.BatchNo, detail.TrxLineNo, detail.DocumentRevision,
                batch.PostedCount, batch.TrxType, batch.TrxDtTime, poLine.PoNo, poLine.PoRelNo, poLine.Line, detail.ICode,
                detail.TrxType == IvTrxTypes.VendorReturn ? detail.FrPurQty ?? detail.FrStdQty : detail.ToPurQty,
                detail.TrxType == IvTrxTypes.VendorReturn ? detail.FrPurUom ?? detail.FrStdUom : detail.ToPurUom,
                detail.TrxType == IvTrxTypes.VendorReturn ? detail.FrStdQty : detail.ToStdQty,
                detail.TrxType == IvTrxTypes.VendorReturn ? detail.FrStdUom : detail.ToStdUom,
                detail.Remarks, new OrderFact(poLine.Order.PoNo, poLine.Order.PoRelNo, poLine.Order.CreatedBy,
                    poLine.Order.VendCode, poLine.Order.VendName, poLine.Order.Status, poLine.Order.PoDate,
                    poLine.Order.PoType, poLine.Order.OneTime ?? false, poLine.Order.RowVersion),
                stockItem != null && stockItem.StockControl && !(poLine.OneTime ?? poLine.Order.OneTime ?? false),
                poLine.ICode, poLine.PurchaseUom, poLine.StdUom, poLine.PackSz);

        var scopedMovements = (await BoundedAsync(movementQuery, data, ct))
            .Where(movement => (returnsAllowed || latestKeys.Contains(movement.Key)) && IsOrderCandidate(movement.Order)).ToArray();
        foreach (var movement in scopedMovements)
        {
            if (RequiresOrderApproval(movement.Order, gate))
                TrackApprovalKey(data, (Clean(movement.Order.No)!, movement.Order.Release));
        }
        foreach (var movement in scopedMovements)
        {
            if (!await CanReadOrderAsync(db, gate, data, movement.Order, ct)) continue;
            result.Add(movement);
            data.SourceVersions.Add($"IV/{movement.Id}/{movement.Revision}/{movement.PostedCount}");
        }
        return result;
    }

    private static void BuildDelivery(PoSupplierPerformanceQuery query, Gate gate, Dataset data, Candidate candidate,
        List<(OrderLineFact Line, DeliveryResult Result, string? Issue)> lines, ILookup<PoLineKey, MovementFact> movements,
        bool returnsAllowed, bool backlogAllowed)
    {
        var from = query.DateFrom!.Value;
        var through = query.DateTo!.Value;
        var normal = lines.Where(entry => entry.Issue is null).ToArray();
        var stats = SummarizeDelivery(normal.Select(entry => entry.Result), from, through, gate.Today);
        var rows = new List<PoSupplierPerformanceEvidence>();
        foreach (var (line, result, issue) in lines)
        {
            var due = issue is null && IsDue(result, from, through, gate.Today);
            var flags = new List<PoSupplierPerformanceMetric>();
            if (due)
            {
                flags.AddRange([DueLines, Otif, CompletedOnTime]);
                if (returnsAllowed) flags.Add(InFull);
                if (result.CompletionDaysLate > 0) flags.Add(LateDays);
            }
            else if (issue is not null || line.Eta is null || line.Eta.Value.Date >= gate.Today)
            {
                flags.Add(Exceptions);
            }
            if (flags.Count == 0) continue;
            var note = issue ?? (line.Eta is null ? "No due date"
                : line.Eta.Value.Date > gate.Today ? "Upcoming"
                : line.Eta.Value.Date == gate.Today && result.Walk.FullyReceivedDate is null ? "Due today"
                : result.CompletionDaysLate > 0 ? "Received in full after ETA"
                : result.Walk.FullyReceivedDate is null ? "Open after ETA" : "Received in full by ETA");
            rows.Add(OrderRow(line, candidate.Key, line.Eta, note, flags) with
            {
                Quantity = line.Ordered, ExpectedDate = line.Eta, CompletedDate = result.Walk.FullyReceivedDate,
                Basis = "PO purchase quantity and latest line ETA"
            });
            rows.AddRange(movements[line.Key].Where(movement => !movement.IsReturn)
                .Select(movement => MovementRow(candidate.Key, movement, flags) with { PeriodDate = line.Eta }));
        }

        var disputed = lines.Any(entry => entry.Issue is "Receipt or return units need verification"
            or "Receipt or return quantities need verification" or "Receipt approval is unverified"
            or "Closed without a verified full receipt");
        candidate.DistinctOrders = stats.DistinctOrders;
        candidate.Otif = disputed ? new(EvidenceState.Incomplete) : stats.OtifPercent is decimal pct
            ? Evidence.Available(pct, stats.DueLines) : new(EvidenceState.NoData);
        candidate.Sections[Delivery] = new(disputed ? Incomplete : rows.Count == 0 ? NoData : Available,
            DeliveryFigures(stats, returnsAllowed), rows, returnsAllowed
                ? [.. DeliveryMenus, MenuCodes.InventoryVendorReturn] : DeliveryMenus,
            returnsAllowed ? null : "Current balance measures require vendor return access.");

        foreach (var month in normal.Where(entry => IsDue(entry.Result, from, through, gate.Today))
                     .GroupBy(entry => Month(entry.Line.Eta!.Value)).OrderBy(group => group.Key))
        {
            var monthly = SummarizeDelivery(month.Select(entry => entry.Result), from, through, gate.Today);
            data.Trends.Add(new(candidate.Key, Delivery, month.Key, DeliveryFigures(monthly, returnsAllowed)));
        }

        if (backlogAllowed)
        {
            var backlog = normal.Where(entry => entry.Line.Balance > 0m).Select(entry => OrderRow(entry.Line,
                candidate.Key, entry.Line.Eta, entry.Line.Eta?.Date < gate.Today
                    ? entry.Result.NetReceived > 0m ? "Overdue partial receipt" : "Overdue"
                    : entry.Result.NetReceived > 0m ? "Partial receipt" : "Open", [StockBacklog]) with
                { Quantity = entry.Line.Balance, Basis = "Current open purchase quantity" }).ToArray();
            candidate.Sections[Outstanding] = new(disputed ? Incomplete : backlog.Length == 0 ? NoData : Available,
                [new(StockBacklog, backlog.Length, "lines")], backlog,
                [.. DeliveryMenus, MenuCodes.InventoryVendorReturn, MenuCodes.PurchaseOrderOutstanding]);
        }
    }

    private static PoSupplierPerformanceFigure[] DeliveryFigures(DeliveryMetrics result, bool returnsAllowed)
    {
        var figures = new List<PoSupplierPerformanceFigure>
        {
            new(DueLines, result.DueLines, "lines"),
            new(Otif, result.OtifPercent, "%", result.OnTimeLines, result.DueLines),
            new(CompletedOnTime, result.CompletedOnTimePercent, "%", result.OnTimeLines, result.CompletedLines),
            new(LateDays, result.AverageLateDays, "average days"),
            new(LateDays, result.MaximumLateDays, "maximum days")
        };
        if (returnsAllowed) figures.Add(new(InFull, result.InFullPercent, "%", result.InFullLines, result.DueLines));
        return [.. figures];
    }

    private static void BuildReturns(PoSupplierPerformanceQuery query, Gate gate, Dataset data, List<MovementFact> movements)
    {
        var from = query.DateFrom!.Value;
        var through = query.DateTo!.Value;
        foreach (var supplier in movements.Where(movement => movement.Stock)
                     .GroupBy(movement => movement.Order.Supplier!, StringComparer.OrdinalIgnoreCase))
        {
            var receipts = supplier.Where(movement => movement.TrxType == IvTrxTypes.GoodsReceive).ToArray();
            var returns = supplier.Where(movement => movement.IsReturn).ToArray();
            var stats = SummarizeReturns(receipts.Select(movement => new ReceiptEvent(movement.Key, movement.Date)),
                returns.Select(movement => new ReturnEvent(movement.Key, movement.BatchId, movement.Date)), from, through, gate.Today);
            var disputed = !stats.Reconciled || receipts.Any(movement => !MovementMatches(movement))
                || returns.Any(movement => !MovementMatches(movement));
            if (stats.ReceiptLines == 0 && stats.DocumentsInRange == 0 && !disputed) continue;

            var candidate = data.Supplier(supplier.Key, supplier.First().Order.Name);
            var cohort = receipts.Where(movement => Within(movement.Date, from, through))
                .GroupBy(movement => movement.Key).ToDictionary(group => group.Key, group => group.Min(movement => movement.Date));
            var returned = returns.Where(movement => Within(movement.Date, from, through) ||
                (cohort.TryGetValue(movement.Key, out var firstReceipt) && movement.Date >= firstReceipt)).ToArray();
            var rows = receipts.Where(movement => Within(movement.Date, from, through))
                .Select(movement => MovementRow(candidate.Key, movement, [ReturnIncidence]))
                .Concat(returned.Select(movement => MovementRow(candidate.Key, movement,
                    Within(movement.Date, from, through) ? [ReturnDocuments, ReturnIncidence] : [ReturnIncidence]) with
                {
                    Basis = cohort.TryGetValue(movement.Key, out var firstReceipt) && movement.Date >= firstReceipt
                        ? "Linked return in the receipt cohort" : "Return outside the receipt cohort"
                })).ToArray();
            candidate.ReturnScore = disputed ? new(EvidenceState.Incomplete) : stats.IncidencePercent is decimal incidence
                ? Evidence.Available(100m - incidence, stats.ReceiptLines) : new(EvidenceState.NoData);
            candidate.Sections[Returns] = new(disputed ? Incomplete : Available,
                [new(ReturnDocuments, stats.DocumentsInRange, "documents"),
                    new(ReturnIncidence, disputed ? null : stats.IncidencePercent, "%", stats.ReturnedLines, stats.ReceiptLines)],
                rows, ReturnMenus, disputed ? "Some return chronology or quantities need verification." : null);
            foreach (var month in returns.Where(movement => Within(movement.Date, from, through)).GroupBy(movement => Month(movement.Date)))
                data.Trends.Add(new(candidate.Key, Returns, month.Key, [new(ReturnDocuments, month.Select(row => row.BatchId).Distinct().Count(), "documents")]));
        }
    }

    private static bool IsOrderCandidate(OrderFact order) => !PoOrderPurpose.IsSubcon(order.Purpose) && IsKnownCode(order.Supplier);

    private bool RequiresOrderApproval(OrderFact order, Gate gate) =>
        PoOrderReadPolicy.RequiresApprovalReader(orderOptions.Value.SelfViewEdit, order.Owner, gate.User);

    private async Task<bool> CanReadOrderAsync(AppDbContext db, Gate gate, Dataset data, OrderFact order, CancellationToken ct)
    {
        if (!gate.Read(MenuCodes.PurchaseOrder)) return false;
        if (!RequiresOrderApproval(order, gate)) return true;
        var key = (Clean(order.No)!, order.Release);
        if (!data.OrderReads.TryGetValue(key, out var visible))
        {
            visible = await approval.CanReadDocumentAsync(db, gate.Company, gate.Branch, ProcurementApprovalDocTypes.Po,
                order.No, order.Release, gate.User, ct);
            data.OrderReads.Add(key, visible);
        }
        return visible;
    }

    private async Task<bool> CanUseReceiptCommitmentAsync(AppDbContext db, Gate gate, Dataset data, OrderFact order, CancellationToken ct)
    {
        var key = (Clean(order.No)!, order.Release);
        if (!data.ReceiptReads.TryGetValue(key, out var visible))
        {
            visible = await approval.IsPoVisibleForGrAsync(db, gate.Company, gate.Branch, order.No, order.Release, ct);
            data.ReceiptReads.Add(key, visible);
        }
        return visible;
    }

    private static void TrackApprovalKey(Dataset data, (string No, short Release) key)
    {
        data.GuardedOrders.Add(key);
        if (data.GuardedOrders.Count > MaxGuardedRevisions) throw new ReadLimitException();
    }

    private static PoSupplierPerformanceEvidence OrderRow(OrderLineFact line, string candidate, DateTime? date,
        string? note, IReadOnlyList<PoSupplierPerformanceMetric> metrics) =>
        new($"PO/{line.Order.No}/{line.Order.Release}/{line.Line}", candidate, line.Item, date, "PO", line.Order.No,
            line.Order.Release, line.Line, note, metrics) { CanNavigate = true, Uom = line.Uom };

    private static PoSupplierPerformanceEvidence MovementRow(string candidate, MovementFact movement,
        IReadOnlyList<PoSupplierPerformanceMetric> metrics) =>
        new($"IV/{movement.Id}", candidate, movement.Item, movement.Date, movement.TrxType,
            movement.BatchNo.ToString(System.Globalization.CultureInfo.InvariantCulture), null, movement.TrxLine,
            movement.Remarks, metrics)
        {
            CanNavigate = true, Quantity = movement.Quantity, Uom = movement.Uom,
            StandardQuantity = movement.StandardQuantity, StandardUom = movement.StandardUom
        };

    private static bool MovementMatches(MovementFact movement) =>
        SameCode(movement.Item, movement.OrderItem) && SameCode(movement.Uom, movement.OrderUom)
        && SameCode(movement.StandardUom, movement.OrderStdUom) && movement.Quantity is > 0m
        && movement.StandardQuantity is > 0m &&
        TryStandardQuantity(movement.Quantity.Value, movement.StandardQuantity.Value, movement.Pack, movement.Uom, movement.StandardUom, out _);

    private static bool Within(DateTime date, DateTime from, DateTime through) => date.Date >= from.Date && date.Date <= through.Date;
    private static DateTime Month(DateTime date) => new(date.Year, date.Month, 1);
    private static bool IsKnownCode(string? code) => !string.IsNullOrWhiteSpace(code);
    private static string[] PriceSources(PoSupplierPerformanceQuery query, IEnumerable<string> sources) =>
        (CostOriginMenu(query) == GateMenu ? sources : sources.Append(CostOriginMenu(query))).Distinct(StringComparer.Ordinal).ToArray();

    private static void Add<TKey, TValue>(Dictionary<TKey, List<TValue>> entries, TKey key, TValue value) where TKey : notnull
    {
        if (!entries.TryGetValue(key, out var list)) entries.Add(key, list = []);
        list.Add(value);
    }
}
