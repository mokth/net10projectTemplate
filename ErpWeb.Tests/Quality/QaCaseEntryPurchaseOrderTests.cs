using ErpWeb.Core.Quality;
using ErpWeb.UI.Quality;

namespace ErpWeb.Tests.Quality;

[Trait(TestCategories.Name, TestCategories.Quality)]
public class QaCaseEntryPurchaseOrderTests
{
    [Fact]
    public void Picker_keeps_two_purchase_orders_with_the_same_item_and_line_number()
    {
        var entry = new EntryHarness();
        entry.Select(Source("PO-1", "SUP-1"));
        entry.Select(Source("PO-2", "SUP-1"));
        entry.Select(Source("PO-1", "SUP-1"));

        Assert.Equal(new[] { "PO-1", "PO-2" }, entry.SelectedPoNumbers);
        Assert.Equal("PO-1", entry.HeaderPo);
        Assert.Equal("Multiple purchase orders", entry.DisplayedPo);
        Assert.Equal(new[] { "PO PO-1 / 1 · Line 1", "PO PO-2 / 1 · Line 1" }, entry.LineLabels);

        entry.RemoveFirst();
        Assert.Equal("PO-2 / 1", entry.DisplayedPo);
        Assert.False(entry.LinkMatchesLines);
    }

    [Fact]
    public void Picker_rejects_a_purchase_order_from_a_different_supplier()
    {
        var entry = new EntryHarness();
        entry.Select(Source("PO-1", "SUP-1"));
        entry.Select(Source("PO-2", "SUP-2"));

        Assert.Equal(new[] { "PO-1" }, entry.SelectedPoNumbers);
        Assert.Equal("PO-1", entry.HeaderPo);
        Assert.Contains("same supplier", entry.PickerError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Legacy_delivery_without_a_po_keeps_its_source_display()
    {
        var entry = new EntryHarness();
        entry.SeedLegacyDelivery();
        Assert.Equal("DELIVERY-1", entry.DisplayedSource);
    }

    private static QaSourceRow Source(string po, string supplier) => new()
    {
        SourceType = QaSourceTypes.IncomingPreGrn,
        SourceDocNo = po,
        PoNo = po,
        PoRelNo = 1,
        PoLineNo = 1,
        SupplierCode = supplier,
        ItemCode = "A100",
        Uom = "EA",
        Qty = 1m
    };

    private sealed class EntryHarness : QaCaseEntry
    {
        public void Select(QaSourceRow row) => SelectSource(row);
        public string? HeaderPo => Header.PoNo;
        public string? DisplayedPo => PurchaseOrderDisplay;
        public string? DisplayedSource => SourceDocumentDisplay;
        public string? PickerError => SourcePopupError;
        public bool LinkMatchesLines => SourceLinkMatchesLines;
        public string?[] SelectedPoNumbers => Lines.Select(x => x.ToSave().PoNo).ToArray();
        public string?[] LineLabels => Lines.Select(LinePurchaseOrder).ToArray();
        public void RemoveFirst() => RemoveLine(Lines[0]);
        public void SeedLegacyDelivery()
        {
            Header.SourceType = QaSourceTypes.IncomingPreGrn;
            Header.SourceDocNo = "DELIVERY-1";
            Lines.Add(new LineEditor { LineNo = 1, ItemCode = "A100", Uom = "EA", Qty = 1m });
        }
    }
}
