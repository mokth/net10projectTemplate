using Microsoft.Extensions.Configuration;

namespace ErpWeb.Core.Reporting;

/// <summary>
/// Feature-off policy for the new versioned report path only. This is not an
/// authorization check: callers must first authorize and read the exact document.
/// The existing trusted report path deliberately does not call this policy.
/// </summary>
public static class ReportLayoutPolicy
{
    public const string LayoutsFeatureKey = "Features:ReportLayouts";
    public const string DesignerFeatureKey = "Features:ReportDesigner";

    public static bool LayoutsEnabled(IConfiguration configuration) =>
        configuration.GetValue<bool>(LayoutsFeatureKey);

    public static bool DesignerRequested(IConfiguration configuration) =>
        LayoutsEnabled(configuration) && configuration.GetValue<bool>(DesignerFeatureKey);

    public enum CopyMark { Denied, Draft, CurrentCopy }

    // Status is read from the authorized, exact persisted revision. In particular,
    // approved NEW POs are still DRAFT, not CURRENT COPY (owner decision 2026-12-26).
    // Unknown, missing or unsupported statuses/targets fail closed.
    public static CopyMark GetCopyMark(string module, string docType, string? operationalStatus) =>
        (module, docType, operationalStatus) switch
        {
            (ReportModules.Sales, ReportDocTypes.Invoice, "NEW") => CopyMark.Draft,
            (ReportModules.Sales, ReportDocTypes.Invoice, "POSTED") => CopyMark.CurrentCopy,
            (ReportModules.Procurement, ReportDocTypes.PurchaseOrder, "NEW") => CopyMark.Draft,
            (ReportModules.Procurement, ReportDocTypes.PurchaseOrder, "OPEN" or "RECEIVED" or "CLOSED") => CopyMark.CurrentCopy,
            (ReportModules.Sales, ReportDocTypes.SalesOrder, "NEW") => CopyMark.Draft,
            (ReportModules.Sales, ReportDocTypes.SalesOrder, "SHIPPED" or "CLOSED") => CopyMark.CurrentCopy,
            (ReportModules.Procurement, ReportDocTypes.PurchaseRequisition, "NEW" or "OPEN") => CopyMark.Draft,
            (ReportModules.Procurement, ReportDocTypes.PurchaseRequisition, "APPROVED" or "PARTIALLY_ORDERED" or "FULLY_ORDERED") => CopyMark.CurrentCopy,
            (ReportModules.Inventory, ReportDocTypes.StockCount, "DRAFT" or "COUNTED" or "ROLLED_BACK") => CopyMark.Draft,
            (ReportModules.Inventory, ReportDocTypes.StockCount, "POSTED") => CopyMark.CurrentCopy,
            (ReportModules.Production, ReportDocTypes.WorkOrder, "DRAFT") => CopyMark.Draft,
            (ReportModules.Production, ReportDocTypes.WorkOrder, "RELEASED" or "IN_PROGRESS" or "COMPLETED" or "CLOSED") => CopyMark.CurrentCopy,
            (ReportModules.Sales, ReportDocTypes.DeliveryOrder or ReportDocTypes.CreditNote or ReportDocTypes.DebitNote, "NEW") => CopyMark.Draft,
            (ReportModules.Sales, ReportDocTypes.DeliveryOrder or ReportDocTypes.CreditNote or ReportDocTypes.DebitNote, "POSTED") => CopyMark.CurrentCopy,
            (ReportModules.Procurement, ReportDocTypes.PurchaseInvoice or ReportDocTypes.PurchaseCreditNote or ReportDocTypes.PurchaseDebitNote, "NEW") => CopyMark.Draft,
            (ReportModules.Procurement, ReportDocTypes.PurchaseInvoice or ReportDocTypes.PurchaseCreditNote or ReportDocTypes.PurchaseDebitNote, "POSTED") => CopyMark.CurrentCopy,
            (ReportModules.Inventory, not ReportDocTypes.StockCount, "NEW") when ReportLayoutCodec.Supports(module,docType) => CopyMark.Draft,
            (ReportModules.Inventory, not ReportDocTypes.StockCount, "POSTED") when ReportLayoutCodec.Supports(module,docType) => CopyMark.CurrentCopy,
            (ReportModules.Production, not ReportDocTypes.WorkOrder, "NEW") when ReportLayoutCodec.Supports(module,docType) => CopyMark.Draft,
            (ReportModules.Production, not ReportDocTypes.WorkOrder, "POSTED") when ReportLayoutCodec.Supports(module,docType) => CopyMark.CurrentCopy,
            (ReportModules.Sales,ReportDocTypes.Quotation,"NEW")=>CopyMark.Draft,
            (ReportModules.Sales,ReportDocTypes.Quotation,"SENT" or "ACCEPTED" or "CLOSED" or "LOST" or "EXPIRED" or "SUPERSEDED")=>CopyMark.CurrentCopy,
            (ReportModules.Sales,ReportDocTypes.DeliveryRequest,"DRAFT")=>CopyMark.Draft,
            (ReportModules.Sales,ReportDocTypes.DeliveryRequest,"RELEASED" or "IN_PRODUCTION" or "COMPLETED")=>CopyMark.CurrentCopy,
            (ReportModules.Procurement,ReportDocTypes.SelfBilledInvoice or ReportDocTypes.SelfBilledCreditNote or ReportDocTypes.SelfBilledDebitNote,"NEW")=>CopyMark.Draft,
            (ReportModules.Procurement,ReportDocTypes.SelfBilledInvoice or ReportDocTypes.SelfBilledCreditNote or ReportDocTypes.SelfBilledDebitNote,"POSTED")=>CopyMark.CurrentCopy,
            (ReportModules.Procurement,ReportDocTypes.Sourcing,"DRAFT" or "COLLECTING_QUOTES" or "READY_TO_COMPARE" or "AWAITING_AWARD")=>CopyMark.Draft,
            (ReportModules.Procurement,ReportDocTypes.Sourcing,"AWARDED" or "PARTIALLY_CONVERTED" or "CONVERTED")=>CopyMark.CurrentCopy,
            (ReportModules.Qa,ReportDocTypes.QualityCase,"DRAFT" or "SUBMITTED" or "IN_INSPECTION" or "PENDING_REVIEW")=>CopyMark.Draft,
            (ReportModules.Qa,ReportDocTypes.QualityCase,"APPROVED" or "REJECTED" or "CLOSED")=>CopyMark.CurrentCopy,
            (ReportModules.SubCon,ReportDocTypes.SendOut or ReportDocTypes.ReceiveBack,"NEW")=>CopyMark.Draft,
            (ReportModules.SubCon,ReportDocTypes.SendOut or ReportDocTypes.ReceiveBack,"POSTED")=>CopyMark.CurrentCopy,
            _ => CopyMark.Denied
        };

    // Self-billed purchase documents do not use ERP POST/ROLLBACK; their active
    // lifecycle is driven by LHDN MyInvois status (IrbmStatus), while historical
    // pre-retirement rows may carry legacy Status = "POSTED" with blank IrbmStatus.
    public static CopyMark GetSelfBilledCopyMark(string? operationalStatus, string? irbmStatus)
    {
        var status = operationalStatus?.Trim().ToUpperInvariant() ?? string.Empty;
        var irbm = irbmStatus?.Trim().ToUpperInvariant() ?? string.Empty;
        if (status is not ("NEW" or "POSTED")) return CopyMark.Denied;
        if (irbm is "CANCELLED" or "REJECTED" or "INVALID" or "SUBMITTING" or "SUBMITTED") return CopyMark.Denied;
        if (irbm == "VALID" || (irbm.Length == 0 && status == "POSTED")) return CopyMark.CurrentCopy;
        if (status == "NEW" && irbm is "" or "NEW" or "FAILED") return CopyMark.Draft;
        return CopyMark.Denied;
    }
}
