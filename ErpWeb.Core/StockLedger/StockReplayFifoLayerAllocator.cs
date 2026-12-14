using ErpWeb.Core.StockLedger.Costing;
using ErpWeb.Model.Entities.StockLedger;

namespace ErpWeb.Core.StockLedger;

public sealed record StockReplayFifoIssueAllocation(
    long LayerId, decimal Quantity, decimal Value, decimal UnitCost);

public sealed record StockReplayFifoIssueAllocationResult(
    IReadOnlyList<StockReplayFifoLayerPosition> Layers,
    IReadOnlyList<StockReplayFifoIssueAllocation> Allocations,
    decimal TotalQuantity, decimal TotalValue);

/// <summary>
/// Forward-only, read-only FIFO issue allocation over a cloned layer snapshot.
/// The caller must first establish the historical opening layers and ensure
/// all earlier replay events have been applied in canonical order.
/// </summary>
public static class StockReplayFifoLayerAllocator
{
    public static StockReplayFifoIssueAllocationResult AllocateIssue(
        IReadOnlyCollection<StockReplayFifoLayerPosition> source,
        StockReplayEventKey issueKey, decimal quantity)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (issueKey.ClassPriority is not (StockReplayEventKey.OrdinaryClass
                or StockReplayEventKey.CountClass)
            || issueKey.OriginalPostingSequence <= 0
            || quantity <= 0m
            || StockLedgerPrecision.Quantity(quantity) != quantity)
            throw Invalid("FIFO issue needs a valid ordinary key and positive quantity.");
        var layers = source.ToArray();
        if (layers.Select(l => l.LayerId).Distinct().Count() != layers.Length
            || layers.Select(l => l.OriginFactId).Distinct().Count()
                != layers.Length
            || layers.Any(l => !IsValidLayer(l)))
            throw Invalid("FIFO issue has invalid or duplicate source layers.");
        var available = StockLedgerPrecision.Quantity(layers
            .Where(l => AvailableAt(l, issueKey))
            .Sum(l => l.RemainingQuantity));
        if (available < quantity)
            throw new StockLedgerException(new(
                StockLedgerErrorCodes.InsufficientBaseQty,
                $"FIFO layers at {issueKey.EffectiveAt:O} contain {available}, but {quantity} is required."));

        var updated = layers.ToDictionary(l => l.LayerId);
        var allocations = new List<StockReplayFifoIssueAllocation>();
        var remaining = quantity;
        foreach (var layer in layers
            .Where(l => AvailableAt(l, issueKey)
                && l.RemainingQuantity > 0m)
            .OrderBy(ReceiptOrderKey)
            .ThenBy(l => l.OriginFactId)
            .ThenBy(l => l.LayerId))
        {
            if (remaining == 0m)
                break;
            var take = StockLedgerPrecision.Quantity(
                Math.Min(remaining, layer.RemainingQuantity));
            var value = take == layer.RemainingQuantity
                ? layer.RemainingValue
                : StockLedgerPrecision.Money(
                    layer.RemainingValue * take / layer.RemainingQuantity);
            var afterQty = StockLedgerPrecision.Quantity(
                layer.RemainingQuantity - take);
            var afterValue = StockLedgerPrecision.Money(
                layer.RemainingValue - value);
            if (take <= 0m || value < 0m || afterValue < 0m)
                throw Invalid($"FIFO layer {layer.LayerId} has an invalid allocation.");
            allocations.Add(new StockReplayFifoIssueAllocation(layer.LayerId,
                take, value, StockLedgerPrecision.Money(value / take)));
            updated[layer.LayerId] = layer with
            {
                RemainingQuantity = afterQty,
                RemainingValue = afterValue,
                CurrentUnitCost = afterQty == 0m ? 0m
                    : StockLedgerPrecision.Money(afterValue / afterQty),
                Status = afterQty == 0m
                    ? StockFifoLayerStatuses.Closed
                    : StockFifoLayerStatuses.Open
            };
            remaining = StockLedgerPrecision.Quantity(remaining - take);
        }
        if (remaining != 0m)
            throw Invalid("FIFO issue did not consume its full planned quantity.");
        var result = layers.Select(l => updated[l.LayerId]).ToArray();
        var totalValue = StockLedgerPrecision.Money(
            allocations.Sum(a => a.Value));
        if (StockLedgerPrecision.Quantity(result.Sum(l => l.RemainingQuantity))
                != StockLedgerPrecision.Quantity(
                    layers.Sum(l => l.RemainingQuantity) - quantity)
            || StockLedgerPrecision.Money(result.Sum(l => l.RemainingValue))
                != StockLedgerPrecision.Money(
                    layers.Sum(l => l.RemainingValue) - totalValue))
            throw Invalid("FIFO issue does not conserve layer quantity and value.");
        return new(result, allocations, quantity, totalValue);
    }

    internal static bool IsValidLayer(StockReplayFifoLayerPosition l) =>
        l.LayerId > 0 && l.OriginFactId > 0
        && l.OriginPostingSequence > 0
        && l.OriginalQuantity > 0m && l.OriginalValue >= 0m
        && (l.ReceiptKey is not { } receiptKey
            || receiptKey.EffectiveAt == l.ReceiptEffectiveAt
                && receiptKey.OriginalPostingSequence == l.OriginPostingSequence
                && receiptKey.ClassPriority is (StockReplayEventKey.OrdinaryClass
                    or StockReplayEventKey.CountClass))
        && l.RemainingQuantity >= 0m && l.RemainingValue >= 0m
        && l.RemainingQuantity <= l.OriginalQuantity
        && (l.RemainingQuantity != 0m || l.RemainingValue == 0m)
        && l.Status == (l.RemainingQuantity == 0m
            ? StockFifoLayerStatuses.Closed
            : StockFifoLayerStatuses.Open)
        && StockLedgerPrecision.Quantity(l.RemainingQuantity) == l.RemainingQuantity
        && StockLedgerPrecision.Money(l.RemainingValue) == l.RemainingValue;

    internal static int CompareLayerOrder(
        StockReplayFifoLayerPosition left,
        StockReplayFifoLayerPosition right)
    {
        var cmp = ReceiptOrderKey(left).CompareTo(ReceiptOrderKey(right));
        if (cmp != 0)
            return cmp;
        cmp = left.OriginFactId.CompareTo(right.OriginFactId);
        if (cmp != 0)
            return cmp;
        return left.LayerId.CompareTo(right.LayerId);
    }

    internal static bool AvailableAt(StockReplayFifoLayerPosition layer,
        StockReplayEventKey issueKey) =>
        layer.ReceiptKey is { } receiptKey
            ? receiptKey.CompareTo(issueKey) < 0
            : layer.ReceiptEffectiveAt < issueKey.EffectiveAt
                || layer.ReceiptEffectiveAt == issueKey.EffectiveAt
                    && (issueKey.ClassPriority == StockReplayEventKey.CountClass
                        || layer.OriginPostingSequence
                            < issueKey.OriginalPostingSequence);

    internal static StockReplayEventKey ReceiptOrderKey(
        StockReplayFifoLayerPosition layer) =>
        layer.ReceiptKey ?? new StockReplayEventKey(
            layer.ReceiptEffectiveAt, StockReplayEventKey.OrdinaryClass,
            layer.OriginPostingSequence, string.Empty, 0);

    private static StockLedgerException Invalid(string message) =>
        new(new StockLedgerError(StockLedgerErrorCodes.LedgerMismatch, message));
}

/// <summary>
/// Internal mutable FIFO replay cursor used by <see cref="StockReplayFifoTailProjector"/>
/// to avoid O(N * L) layer-array cloning, dictionary rebuilds, and re-sorting across
/// multi-event tails while preserving exact allocation, validation, and output order.
/// </summary>
internal sealed class StockReplayFifoReplayCursor
{
    private readonly List<StockReplayFifoLayerPosition> _layers;
    private readonly List<int> _orderIndices;
    private readonly HashSet<long> _layerIds;
    private readonly HashSet<long> _originFactIds;
    private int _firstOpenOrderPos;
    private decimal _totalRemainingQuantity;
    private decimal _totalRemainingValue;

    public StockReplayFifoReplayCursor(
        IReadOnlyList<StockReplayFifoLayerPosition> opening,
        int estimatedTotalLayers)
    {
        var capacity = Math.Max(opening.Count, estimatedTotalLayers);
        _layers = new List<StockReplayFifoLayerPosition>(capacity);
        _orderIndices = new List<int>(capacity);
        _layerIds = new HashSet<long>(capacity);
        _originFactIds = new HashSet<long>(capacity);

        decimal qty = 0m;
        decimal val = 0m;
        for (var i = 0; i < opening.Count; i++)
        {
            var layer = opening[i];
            if (!_layerIds.Add(layer.LayerId)
                || !_originFactIds.Add(layer.OriginFactId)
                || !StockReplayFifoLayerAllocator.IsValidLayer(layer))
                throw Invalid("FIFO issue has invalid or duplicate source layers.");
            _layers.Add(layer);
            _orderIndices.Add(i);
            qty += layer.RemainingQuantity;
            val += layer.RemainingValue;
        }

        if (_orderIndices.Count > 1)
            _orderIndices.Sort((a, b) => StockReplayFifoLayerAllocator.CompareLayerOrder(_layers[a], _layers[b]));

        _totalRemainingQuantity = StockLedgerPrecision.Quantity(qty);
        _totalRemainingValue = StockLedgerPrecision.Money(val);
        AdvanceFirstOpen();
    }

    public void AddReceipt(StockReplayFifoLayerPosition receipt)
    {
        if (_layerIds.Contains(receipt.LayerId))
            throw Invalid($"FIFO receipt layer {receipt.LayerId} appears twice.");
        if (!_originFactIds.Add(receipt.OriginFactId)
            || !StockReplayFifoLayerAllocator.IsValidLayer(receipt))
            throw Invalid("FIFO issue has invalid or duplicate source layers.");
        _layerIds.Add(receipt.LayerId);

        var newIdx = _layers.Count;
        _layers.Add(receipt);

        if (_orderIndices.Count == 0
            || StockReplayFifoLayerAllocator.CompareLayerOrder(_layers[_orderIndices[^1]], receipt) <= 0)
        {
            _orderIndices.Add(newIdx);
        }
        else
        {
            var lo = 0;
            var hi = _orderIndices.Count;
            while (lo < hi)
            {
                var mid = lo + ((hi - lo) >> 1);
                if (StockReplayFifoLayerAllocator.CompareLayerOrder(_layers[_orderIndices[mid]], receipt) <= 0)
                    lo = mid + 1;
                else
                    hi = mid;
            }
            _orderIndices.Insert(lo, newIdx);
            if (lo < _firstOpenOrderPos && receipt.RemainingQuantity > 0m)
                _firstOpenOrderPos = lo;
        }

        _totalRemainingQuantity = StockLedgerPrecision.Quantity(_totalRemainingQuantity + receipt.RemainingQuantity);
        _totalRemainingValue = StockLedgerPrecision.Money(_totalRemainingValue + receipt.RemainingValue);
    }

    public (List<StockReplayFifoIssueAllocation> Allocations, decimal TotalValue) AllocateIssue(
        StockReplayEventKey issueKey, decimal quantity, bool depletes)
    {
        if (issueKey.ClassPriority is not (StockReplayEventKey.OrdinaryClass
                or StockReplayEventKey.CountClass)
            || issueKey.OriginalPostingSequence <= 0
            || quantity <= 0m
            || StockLedgerPrecision.Quantity(quantity) != quantity)
            throw Invalid("FIFO issue needs a valid ordinary key and positive quantity.");

        AdvanceFirstOpen();
        var allocations = new List<StockReplayFifoIssueAllocation>(2);
        List<(int LayerIndex, StockReplayFifoLayerPosition Updated)>? updates = depletes ? new(2) : null;
        var remaining = quantity;
        decimal totalValue = 0m;

        for (var pos = _firstOpenOrderPos; pos < _orderIndices.Count && remaining > 0m; pos++)
        {
            var layerIdx = _orderIndices[pos];
            var layer = _layers[layerIdx];
            if (layer.RemainingQuantity == 0m)
                continue;
            if (layer.ReceiptEffectiveAt > issueKey.EffectiveAt)
                break;
            if (!StockReplayFifoLayerAllocator.AvailableAt(layer, issueKey))
                continue;

            var take = StockLedgerPrecision.Quantity(Math.Min(remaining, layer.RemainingQuantity));
            var value = take == layer.RemainingQuantity
                ? layer.RemainingValue
                : StockLedgerPrecision.Money(layer.RemainingValue * take / layer.RemainingQuantity);
            var afterQty = StockLedgerPrecision.Quantity(layer.RemainingQuantity - take);
            var afterValue = StockLedgerPrecision.Money(layer.RemainingValue - value);
            if (take <= 0m || value < 0m || afterValue < 0m)
                throw Invalid($"FIFO layer {layer.LayerId} has an invalid allocation.");

            allocations.Add(new StockReplayFifoIssueAllocation(
                layer.LayerId, take, value, StockLedgerPrecision.Money(value / take)));
            totalValue += value;

            if (updates is not null)
            {
                updates.Add((layerIdx, layer with
                {
                    RemainingQuantity = afterQty,
                    RemainingValue = afterValue,
                    CurrentUnitCost = afterQty == 0m ? 0m
                        : StockLedgerPrecision.Money(afterValue / afterQty),
                    Status = afterQty == 0m
                        ? StockFifoLayerStatuses.Closed
                        : StockFifoLayerStatuses.Open
                }));
            }

            remaining = StockLedgerPrecision.Quantity(remaining - take);
        }

        if (remaining > 0m)
        {
            var available = StockLedgerPrecision.Quantity(quantity - remaining);
            throw new StockLedgerException(new(
                StockLedgerErrorCodes.InsufficientBaseQty,
                $"FIFO layers at {issueKey.EffectiveAt:O} contain {available}, but {quantity} is required."));
        }
        if (remaining != 0m)
            throw Invalid("FIFO issue did not consume its full planned quantity.");

        totalValue = StockLedgerPrecision.Money(totalValue);
        if (updates is not null)
        {
            foreach (var (layerIdx, updatedLayer) in updates)
                _layers[layerIdx] = updatedLayer;
            _totalRemainingQuantity = StockLedgerPrecision.Quantity(_totalRemainingQuantity - quantity);
            _totalRemainingValue = StockLedgerPrecision.Money(_totalRemainingValue - totalValue);
            AdvanceFirstOpen();
        }

        return (allocations, totalValue);
    }

    public List<StockReplayFifoLayerPosition> Complete()
    {
        decimal qty = 0m;
        decimal val = 0m;
        for (var i = 0; i < _layers.Count; i++)
        {
            qty += _layers[i].RemainingQuantity;
            val += _layers[i].RemainingValue;
        }
        if (StockLedgerPrecision.Quantity(qty) != _totalRemainingQuantity
            || StockLedgerPrecision.Money(val) != _totalRemainingValue)
            throw Invalid("FIFO issue does not conserve layer quantity and value.");
        return _layers;
    }

    private void AdvanceFirstOpen()
    {
        while (_firstOpenOrderPos < _orderIndices.Count
            && _layers[_orderIndices[_firstOpenOrderPos]].RemainingQuantity == 0m)
            _firstOpenOrderPos++;
    }

    private static StockLedgerException Invalid(string message) =>
        new(new StockLedgerError(StockLedgerErrorCodes.LedgerMismatch, message));
}
