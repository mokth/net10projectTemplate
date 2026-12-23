using ErpWeb.Core.Inventory;
using ErpWeb.Core.Purchase;
using ErpWeb.UI.Inventory.Transactions;

namespace ErpWeb.Tests.Inventory.Transaction;

[Trait(TestCategories.Name, TestCategories.Inventory)]
public sealed class IvGoodsReceiptPickerStateTests
{
    [Fact]
    public void FromLookup_starts_unselected_and_marks_zero_available_ineligible()
    {
        var eligible = IvGoodsReceiptPoPickerRow.FromLookup(Lookup("PO001", 1, 1, "ITEM1", balance: 100m, draft: 40m, avail: 60m));
        var exhausted = IvGoodsReceiptPoPickerRow.FromLookup(Lookup("PO001", 1, 2, "ITEM2", balance: 100m, draft: 100m, avail: 0m));

        Assert.False(eligible.IsSelected);
        Assert.True(eligible.IsEligible);
        Assert.Equal("PO001|1|1", eligible.RowKey);

        Assert.False(exhausted.IsSelected);
        Assert.False(exhausted.IsEligible);
    }

    [Theory]
    [InlineData(0, 30, false)]
    [InlineData(-1, 30, false)]
    [InlineData(31, 30, false)]
    [InlineData(30.0001, 30, false)]
    [InlineData(10.12345, 30, false)]
    [InlineData(0.0001, 30, true)]
    [InlineData(12.3456, 30, true)]
    [InlineData(30, 30, true)]
    public void ValidateDraftQty_enforces_positive_four_decimal_and_available_bounds(
        decimal qty,
        decimal available,
        bool expectValid)
    {
        var error = IvGoodsReceiptPoPickerLogic.ValidateDraftQty(qty, available);
        Assert.Equal(expectValid, error is null);
    }

    [Fact]
    public void SelectSinglePoGroup_selects_only_eligible_lines_for_one_po_revision()
    {
        var rows = new List<IvGoodsReceiptPoPickerRow>
        {
            IvGoodsReceiptPoPickerRow.FromLookup(Lookup("PO001", 1, 1, "ITEM1", 100m, 0m, 100m)),
            IvGoodsReceiptPoPickerRow.FromLookup(Lookup("PO001", 1, 2, "ITEM2", 50m, 50m, 0m)),
            IvGoodsReceiptPoPickerRow.FromLookup(Lookup("PO001", 1, 3, "ITEM3", 40m, 10m, 30m)),
            IvGoodsReceiptPoPickerRow.FromLookup(Lookup("PO002", 0, 1, "ITEM4", 20m, 0m, 20m))
        };

        var groups = IvGoodsReceiptPoPickerLogic.BuildEligiblePoGroups(rows);
        Assert.Equal(2, groups.Count);
        Assert.Equal("PO001|1", groups[0].Key);
        Assert.Equal(2, groups[0].EligibleCount);
        Assert.Equal("Select all 2 eligible lines for PO PO001 rev 1", groups[0].SelectAllButtonText);
        Assert.Equal("PO002|0", groups[1].Key);
        Assert.Equal(1, groups[1].EligibleCount);

        var draftQtys = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var count = IvGoodsReceiptPoPickerLogic.SelectSinglePoGroup(rows, "PO001|1", draftQtys);

        Assert.Equal(2, count);
        Assert.True(rows[0].IsSelected);
        Assert.Equal(100m, rows[0].DraftRecvQty);
        Assert.False(rows[1].IsSelected); // zero available stays unselected
        Assert.True(rows[2].IsSelected);
        Assert.Equal(30m, rows[2].DraftRecvQty);
        Assert.False(rows[3].IsSelected); // other PO stays unselected
        Assert.Equal(2, draftQtys.Count);
    }

    [Fact]
    public async Task StageImportAsync_applies_partial_draft_quantities_and_preserves_pack_conversion()
    {
        var row1 = IvGoodsReceiptPoPickerRow.FromLookup(Lookup("PO100", 1, 1, "ITEM1", 100m, 0m, 100m, packSz: 12m, lotControl: true));
        var row2 = IvGoodsReceiptPoPickerRow.FromLookup(Lookup("PO100", 1, 2, "ITEM2", 50m, 10m, 40m, packSz: 1m, lotControl: false));
        var existing = new List<IvGoodsReceiptLineVm>();
        var draftQtys = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase)
        {
            [row1.RowKey] = 30m,
            [row2.RowKey] = 15.25m
        };

        var stage = await IvGoodsReceiptPoPickerLogic.StageImportAsync(
            [row1, row2],
            draftQtys,
            existing,
            isStockGr: true,
            resolveWarehouse: (poWh, defWh) => poWh ?? defWh ?? "WH1",
            resolveLocationAsync: (wh, defLoc) => Task.FromResult(defLoc ?? "LOC1"),
            allocateLotAsync: (iCode, reserved) => Task.FromResult<(bool, string?, string?)>((true, "LOT-001", null)),
            defaultItemStatus: () => IvItemStatuses.Active,
            isStillCurrent: () => true);

        Assert.True(stage.Succeeded);
        Assert.False(stage.AbortedStale);
        Assert.Empty(existing); // staging must not mutate existing lines before caller commits
        Assert.Equal(2, stage.StagedLines.Count);
        Assert.Equal(100m, stage.StagedLines[0].FrPurQty);
        Assert.Equal(30m, stage.StagedLines[0].ToRecvQty);
        Assert.Equal(PoOrderCalc.ComputeStdQty(30m, 12m), stage.StagedLines[0].ToStdQty);
        Assert.Equal("LOT-001", stage.StagedLines[0].ToLotNo);
        Assert.Equal(40m, stage.StagedLines[1].FrPurQty);
        Assert.Equal(15.25m, stage.StagedLines[1].ToRecvQty);
    }

    [Fact]
    public async Task StageImportAsync_rolls_back_atomically_on_late_lot_allocation_failure()
    {
        var existingLine = new IvGoodsReceiptLineVm
        {
            LineNo = 1,
            PoNo = "PO099",
            PoRelNo = 1,
            PoLineNo = 1,
            ICode = "LOTITEM",
            ToLotNo = "LOT-EXISTING",
            LotControl = true,
            FrPurQty = 10m,
            ToRecvQty = 10m
        };
        var existingLines = new List<IvGoodsReceiptLineVm> { existingLine };
        var baselineLots = IvGoodsReceiptPoPickerLogic.CloneReservedLotsByItem(existingLines);

        var row1 = IvGoodsReceiptPoPickerRow.FromLookup(Lookup("PO100", 1, 1, "LOTITEM", 20m, 0m, 20m, lotControl: true));
        var row2 = IvGoodsReceiptPoPickerRow.FromLookup(Lookup("PO100", 1, 2, "LOTITEM", 20m, 0m, 20m, lotControl: true));
        var draftQtys = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase)
        {
            [row1.RowKey] = 5m,
            [row2.RowKey] = 5m
        };

        var calls = 0;
        var seenReservedCounts = new List<int>();
        var stage = await IvGoodsReceiptPoPickerLogic.StageImportAsync(
            [row1, row2],
            draftQtys,
            existingLines,
            isStockGr: true,
            resolveWarehouse: (_, _) => "WH1",
            resolveLocationAsync: (_, _) => Task.FromResult("LOC1"),
            allocateLotAsync: (iCode, reserved) =>
            {
                calls++;
                seenReservedCounts.Add(reserved.Count);
                return calls == 1
                    ? Task.FromResult<(bool, string?, string?)>((true, "LOT-NEW-1", null))
                    : Task.FromResult<(bool, string?, string?)>((false, null, "Lot generator exhausted for LOTITEM."));
            },
            defaultItemStatus: () => IvItemStatuses.Active,
            isStillCurrent: () => true);

        Assert.False(stage.Succeeded);
        Assert.False(stage.AbortedStale);
        Assert.Empty(stage.StagedLines);
        Assert.Contains("LOTITEM", stage.ErrorMessage);
        Assert.Equal([1, 2], seenReservedCounts);
        Assert.Single(existingLines);
        Assert.Equal(["LOT-EXISTING"], baselineLots["LOTITEM"]);
        Assert.Equal(["LOT-EXISTING"], IvGoodsReceiptPoPickerLogic.CloneReservedLotsByItem(existingLines)["LOTITEM"]);
    }

    [Fact]
    public async Task StageImportAsync_aborts_cleanly_when_generation_becomes_stale_mid_flight()
    {
        var row1 = IvGoodsReceiptPoPickerRow.FromLookup(Lookup("PO100", 1, 1, "ITEM1", 10m, 0m, 10m));
        var current = true;
        var existing = new List<IvGoodsReceiptLineVm>();

        var stage = await IvGoodsReceiptPoPickerLogic.StageImportAsync(
            [row1],
            new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase) { [row1.RowKey] = 5m },
            existing,
            isStockGr: true,
            resolveWarehouse: (_, _) => "WH1",
            resolveLocationAsync: (_, _) =>
            {
                current = false; // simulated close/search/type change while awaiting location
                return Task.FromResult("LOC1");
            },
            allocateLotAsync: (_, _) => Task.FromResult<(bool, string?, string?)>((true, "LOT-1", null)),
            defaultItemStatus: () => IvItemStatuses.Active,
            isStillCurrent: () => current);

        Assert.False(stage.Succeeded);
        Assert.True(stage.AbortedStale);
        Assert.Empty(stage.StagedLines);
        Assert.Empty(existing);
    }

    [Fact]
    public async Task StageImportAsync_skips_duplicate_po_keys_and_handles_indirect_ng_without_stock_lookups()
    {
        var existing = new List<IvGoodsReceiptLineVm>
        {
            new() { LineNo = 1, PoNo = "PO200", PoRelNo = 0, PoLineNo = 1, ICode = "SRV1", FrPurQty = 5m, ToRecvQty = 5m }
        };
        var duplicate = IvGoodsReceiptPoPickerRow.FromLookup(Lookup("PO200", 0, 1, "SRV1", 5m, 0m, 5m));
        var fresh = IvGoodsReceiptPoPickerRow.FromLookup(Lookup("PO200", 0, 2, "SRV2", 10m, 0m, 10m));
        var stockLookupCalled = false;

        var stage = await IvGoodsReceiptPoPickerLogic.StageImportAsync(
            [duplicate, fresh],
            new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase)
            {
                [duplicate.RowKey] = 5m,
                [fresh.RowKey] = 4m
            },
            existing,
            isStockGr: false,
            resolveWarehouse: (_, _) => { stockLookupCalled = true; return "WH1"; },
            resolveLocationAsync: (_, _) => { stockLookupCalled = true; return Task.FromResult("LOC1"); },
            allocateLotAsync: (_, _) => { stockLookupCalled = true; return Task.FromResult<(bool, string?, string?)>((true, "L", null)); },
            defaultItemStatus: () => IvItemStatuses.Active,
            isStillCurrent: () => true);

        Assert.True(stage.Succeeded);
        Assert.False(stockLookupCalled);
        var line = Assert.Single(stage.StagedLines);
        Assert.Equal((short)2, line.PoLineNo);
        Assert.Equal(4m, line.ToRecvQty);
        Assert.Equal(string.Empty, line.ToWarehouse);
    }

    private static IvGoodsReceiptPoLineLookupRow Lookup(
        string poNo,
        short relNo,
        short lineNo,
        string iCode,
        decimal balance,
        decimal draft,
        decimal avail,
        decimal packSz = 1m,
        bool lotControl = false) => new()
    {
        PoNo = poNo,
        PoRelNo = relNo,
        PoLineNo = lineNo,
        VendCode = "SUP001",
        VendName = "Acme Supplier",
        ICode = iCode,
        IDesc = $"{iCode} description",
        OrderedQty = balance,
        ReceivedQty = 0m,
        BalanceQty = balance,
        DraftQty = draft,
        AvailableQty = avail,
        PurchaseUom = "BOX",
        StdUom = "PCS",
        PackSz = packSz,
        UnitPrice = 10m,
        ToWarehouse = "WH1",
        LotControl = lotControl
    };
}
