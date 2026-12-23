using ErpWeb.Core.Purchase;
using ErpWeb.UI.Purchase.Transactions;

namespace ErpWeb.Tests.Procurement.Transaction;

[Trait(TestCategories.Name, TestCategories.Purchase)]
public sealed class PoInvoicePickerStateTests
{
    [Fact]
    public void PickerRowVm_keys_strictly_by_po_revision_line_not_amount_dependent_display_text()
    {
        var dto1 = PickerDto("PO-100", rev: 1, line: 2, invoiceable: 10m, unitPrice: 12.50m);
        var dto2 = PickerDto("PO-100", rev: 1, line: 2, invoiceable: 7m, unitPrice: 12.50m);
        var dtoRev2 = PickerDto("PO-100", rev: 2, line: 2, invoiceable: 7m, unitPrice: 12.50m);

        Assert.NotEqual(dto1.DisplayText, dto2.DisplayText);
        Assert.Equal(
            PoInvoicePickerRowVm.FromDto(dto1).RowKey,
            PoInvoicePickerRowVm.FromDto(dto2).RowKey);
        Assert.NotEqual(
            PoInvoicePickerRowVm.FromDto(dto1).RowKey,
            PoInvoicePickerRowVm.FromDto(dtoRev2).RowKey);
    }

    [Theory]
    [InlineData(0, 50, false)]
    [InlineData(-5, 50, false)]
    [InlineData(51, 50, false)]
    [InlineData(50.0001, 50, false)]
    [InlineData(12.12345, 50, false)]
    [InlineData(0.0001, 50, true)]
    [InlineData(25.5, 50, true)]
    [InlineData(50, 50, true)]
    public void ValidateDraftQty_enforces_positive_four_decimal_and_invoiceable_bounds(
        decimal qty,
        decimal invoiceable,
        bool expectValid)
    {
        var error = PoInvoicePickerLogic.ValidateDraftQty(qty, invoiceable);
        Assert.Equal(expectValid, error is null);
    }

    [Fact]
    public void MergePickerPage_deduplicates_by_po_rev_line_and_flags_paging_shift_on_append()
    {
        var page1 = PoInvoicePickerLogic.MergePickerPage(
            [],
            [
                PickerDto("PO-1", 1, 1, 10m, 5m),
                PickerDto("PO-1", 1, 2, 20m, 5m)
            ],
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            append: false,
            previousTotalCount: 0,
            newTotalCount: 3);

        Assert.False(page1.PagingShifted);
        Assert.Equal(2, page1.Rows.Count);

        // Page 2 returns a shifted duplicate (same PO/rev/line, different invoiceable qty) + 1 new row
        var page2 = PoInvoicePickerLogic.MergePickerPage(
            page1.Rows,
            [
                PickerDto("PO-1", 1, 2, 15m, 5m),
                PickerDto("PO-1", 1, 3, 30m, 5m)
            ],
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            append: true,
            previousTotalCount: 3,
            newTotalCount: 3);

        Assert.True(page2.PagingShifted);
        Assert.Equal(3, page2.Rows.Count);
        Assert.Equal(["PO-1|1|1", "PO-1|1|2", "PO-1|1|3"], page2.Rows.Select(x => x.RowKey).ToArray());
    }

    [Fact]
    public void CreateLineEdit_preserves_rounding_parity_between_untouched_defaults_and_edited_partial_quantities()
    {
        // Midpoint case: 1 * 1.005 = 1.005 -> ToEven gives 1.00, AwayFromZero gives 1.01
        var midpointRow = PoInvoicePickerRowVm.FromDto(
            PickerDto("PO-2", 1, 1, invoiceable: 1m, unitPrice: 1.005m, taxGroup: "SR", isInclusive: true));

        // Untouched default uses original AddSelectedPoLines Math.Round(..., 2) (ToEven)
        var untouched = PoInvoicePickerLogic.CreateLineEdit(midpointRow, draftQty: 1m, allowPartialDraftQty: true);
        Assert.Equal(1m, untouched.Qty);
        Assert.Equal(1.00m, untouched.Amount);
        Assert.Equal(1.00m, untouched.NetAmount);
        Assert.Equal("SR", untouched.TaxGroup);
        Assert.True(untouched.IsInclusive);

        // Edited quantity (draftQty != InvoiceableQty) reuses ApplyLineEditValues (AwayFromZero)
        var editableRow = PoInvoicePickerRowVm.FromDto(
            PickerDto("PO-2", 1, 2, invoiceable: 3m, unitPrice: 1.005m, taxGroup: "SR", isInclusive: false));
        var editedFromPicker = PoInvoicePickerLogic.CreateLineEdit(editableRow, draftQty: 1m, allowPartialDraftQty: true);

        // Compare against untouched add followed by ApplyLineEditValues(1m)
        var viaLinePopup = PoInvoicePickerLogic.CreateLineEdit(editableRow, draftQty: 3m, allowPartialDraftQty: true);
        PoInvoicePickerLogic.ApplyLineEditValues(viaLinePopup, qty: 1m, unitPrice: 1.005m, itemGlCode: null);

        Assert.Equal(viaLinePopup.Qty, editedFromPicker.Qty);
        Assert.Equal(viaLinePopup.UnitPrice, editedFromPicker.UnitPrice);
        Assert.Equal(viaLinePopup.Amount, editedFromPicker.Amount);
        Assert.Equal(viaLinePopup.NetAmount, editedFromPicker.NetAmount);
        Assert.Equal(1.01m, editedFromPicker.Amount);
        Assert.Equal("SR", editedFromPicker.TaxGroup);
    }

    [Fact]
    public void StageSelectedLines_is_atomic_when_any_row_has_invalid_partial_qty_and_preserves_type_cn_path()
    {
        var row1 = PoInvoicePickerRowVm.FromDto(PickerDto("PO-3", 1, 1, invoiceable: 50m, unitPrice: 10m));
        var row2 = PoInvoicePickerRowVm.FromDto(PickerDto("PO-3", 1, 2, invoiceable: 20m, unitPrice: 10m));

        // Invalid partial qty on row2 blocks staging of row1 as well
        var failed = PoInvoicePickerLogic.StageSelectedLines(
            [row1, row2],
            new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase)
            {
                [row1.RowKey] = 25m,
                [row2.RowKey] = 21m
            },
            [],
            allowPartialDraftQty: true);

        Assert.False(failed.Succeeded);
        Assert.Empty(failed.StagedLines);
        Assert.Contains("PO-3/1 line 2", failed.ErrorMessage);

        // Type CN (allowPartialDraftQty = false) keeps full InvoiceableQty default path
        var cnStage = PoInvoicePickerLogic.StageSelectedLines(
            [row1],
            new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase) { [row1.RowKey] = 10m },
            [],
            allowPartialDraftQty: false);

        Assert.True(cnStage.Succeeded);
        var cnLine = Assert.Single(cnStage.StagedLines);
        Assert.Equal(50m, cnLine.Qty);
        Assert.Equal(500m, cnLine.Amount);
    }

    [Fact]
    public void PickerRowVm_exposes_server_po_aggregate_breakdown_fields()
    {
        var dto = new PoInvoicePoLinePickerRow
        {
            PoNo = "PO-9",
            PoRelNo = 1,
            Line = 1,
            ICode = "ITEM9",
            IDesc = "Widget",
            PurchaseUom = "PCS",
            PoUnitPrice = 20m,
            OrderedQty = 100m,
            RecvQty = 80m,
            ReturnQty = 10m,
            NetReceivedQty = 70m,
            InvoicedQty = 50m,
            InvoiceableQty = 20m
        };

        var vm = PoInvoicePickerRowVm.FromDto(dto);

        Assert.Equal(100m, vm.OrderedQty);
        Assert.Equal(80m, vm.RecvQty);
        Assert.Equal(10m, vm.ReturnQty);
        Assert.Equal(70m, vm.NetReceivedQty);
        Assert.Equal(50m, vm.InvoicedQty);
        Assert.Equal(20m, vm.InvoiceableQty);
    }

    private static PoInvoicePoLinePickerRow PickerDto(
        string poNo,
        short rev,
        short line,
        decimal invoiceable,
        decimal unitPrice,
        string? taxGroup = null,
        bool isInclusive = false) => new()
    {
        PoNo = poNo,
        PoRelNo = rev,
        Line = line,
        ICode = $"ITEM{line}",
        IDesc = $"Item {line} description",
        PurchaseUom = "PCS",
        PoUnitPrice = unitPrice,
        OrderedQty = 100m,
        RecvQty = invoiceable,
        ReturnQty = 0m,
        NetReceivedQty = invoiceable,
        InvoicedQty = 0m,
        InvoiceableQty = invoiceable,
        TaxGroup = taxGroup,
        IsInclusive = isInclusive
    };
}
