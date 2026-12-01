using ErpWeb.Core.Inventory;

namespace ErpWeb.Core.StockLedger;

internal static class StockReplayFifoInventoryIssueKinds
{
    internal static bool IsSupported(string? type) =>
        type is IvTrxTypes.MiscellaneousIssue or IvTrxTypes.Scrap;

    internal static bool IsSupportedWac(string? type) =>
        IsSupported(type) || type == IvTrxTypes.VendorReturn;

    internal static bool IsSupportedStandard(string? type) =>
        IsSupportedWac(type);

    // A Vendor Return may be the replay root; later FIFO descendants remain
    // limited to Inventory MI/Scrap until PO-dependent corrections are modeled.
    internal static bool IsSupportedFifoRoot(string? type) =>
        IsSupportedWac(type);

    // Outbound roots shared by Inventory MI/Scrap/VR and Sales SP (SA_DO / SA_INVOICE).
    internal static bool IsSupportedOutboundRoot(string? type) =>
        IsSupportedWac(type) || type == IvTrxTypes.SalesOut;

    internal static (string Type, string Id, string No, string Line) ResolveSourceDocument(
        StockPostingContext context, ErpWeb.Model.Entities.Inventory.IvTrxHistory history)
    {
        var line = string.Equals(history.TrxType, IvTrxTypes.SalesOut, StringComparison.OrdinalIgnoreCase)
            && history.SoLineNo is short soLine
            ? soLine.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : history.TrxLineNo.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (string.Equals(history.TrxType, IvTrxTypes.SalesOut, StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(history.DoNo))
            {
                var doc = history.DoNo.Trim();
                return ("SA_DO", doc, doc, line);
            }
            if (!string.IsNullOrWhiteSpace(history.InvNo))
            {
                var doc = history.InvNo.Trim();
                return ("SA_INVOICE", doc, doc, line);
            }
        }
        return (context.Posting.SourceDocumentType, context.Posting.SourceDocumentId,
            string.IsNullOrWhiteSpace(context.Posting.SourceDocumentNo)
                ? context.Posting.SourceDocumentId
                : context.Posting.SourceDocumentNo, line);
    }

    internal static string MovementCode(string type) => type switch
    {
        IvTrxTypes.MiscellaneousIssue => "ISSUE_OUT",
        IvTrxTypes.Scrap => "SCRAP_OUT",
        IvTrxTypes.VendorReturn => "VENDOR_RETURN_OUT",
        IvTrxTypes.SalesOut => "SALE_OUT",
        _ => throw new StockLedgerException(new(
            StockLedgerErrorCodes.LedgerMismatch,
            "Unsupported FIFO Inventory issue type."))
    };
}
