using DevExpress.XtraReports.UI;
using ErpWeb.Core.Reporting;
using ErpWeb.Report.Designs.Inventory.GoodsReceipt;
using ErpWeb.Report.Designs.Inventory.MiscIssue;
using ErpWeb.Report.Designs.Inventory.MiscReceipt;
using ErpWeb.Report.Designs.Inventory.Scrap;
using ErpWeb.Report.Designs.Inventory.StockAdjustment;
using ErpWeb.Report.Designs.Inventory.StockCount;
using ErpWeb.Report.Designs.Inventory.StockReturn;
using ErpWeb.Report.Designs.Inventory.StockTransfer;
using ErpWeb.Report.Designs.Inventory.VendorReturn;
using ErpWeb.Report.Designs.Procurement.PurchaseCreditNote;
using ErpWeb.Report.Designs.Procurement.PurchaseDebitNote;
using ErpWeb.Report.Designs.Procurement.PurchaseInvoice;
using ErpWeb.Report.Designs.Procurement.PurchaseOrder;
using ErpWeb.Report.Designs.Procurement.PurchaseRequisition;
using ErpWeb.Report.Designs.Production.DailyProduction;
using ErpWeb.Report.Designs.Production.FinishedGoodReceipt;
using ErpWeb.Report.Designs.Production.MaterialIssue;
using ErpWeb.Report.Designs.Production.StockAdjustment;
using ErpWeb.Report.Designs.Production.StockReturn;
using ErpWeb.Report.Designs.Production.WorkOrder;
using ErpWeb.Report.Designs.Production.WorkOrderTransfer;
using ErpWeb.Report.Designs.Sales.CreditNote;
using ErpWeb.Report.Designs.Sales.DebitNote;
using ErpWeb.Report.Designs.Sales.DeliveryOrder;
using ErpWeb.Report.Designs.Sales.Invoice;
using ErpWeb.Report.Designs.Sales.SalesOrder;

namespace ErpWeb.Report.Designs;

public sealed record StandardDesignEntry(
    string Module,
    string DocType,
    string RepxFileName,
    string SqlViewName,
    Func<XtraReport> CreateReport);

/// <summary>
/// Registry of all 26 standard VS 2026 design-time XtraReport classes
/// (Sales, Procurement, Inventory, and Production/Planning).
/// Can be used to export authentic DevExpress 26.1.3 XML .repx files into <c>ErpWeb/Reports/</c>.
/// </summary>
public static class StandardDesignReportCatalog
{
    public static IReadOnlyList<StandardDesignEntry> All { get; } =
    [
        // Sales (5)
        new(ReportModules.Sales, ReportDocTypes.SalesOrder, "SalesOrder.repx", "vw_Rpt_Sales_SalesOrder", () => new SalesOrderReport()),
        new(ReportModules.Sales, ReportDocTypes.DeliveryOrder, "DeliveryOrder.repx", "vw_Rpt_Sales_DeliveryOrder", () => new DeliveryOrderReport()),
        new(ReportModules.Sales, ReportDocTypes.Invoice, "Invoice.repx", "vw_Rpt_Sales_Invoice", () => new InvoiceReport()),
        new(ReportModules.Sales, ReportDocTypes.CreditNote, "CreditNote.repx", "vw_Rpt_Sales_CreditNote", () => new CreditNoteReport()),
        new(ReportModules.Sales, ReportDocTypes.DebitNote, "DebitNote.repx", "vw_Rpt_Sales_DebitNote", () => new DebitNoteReport()),

        // Procurement (5)
        new(ReportModules.Procurement, ReportDocTypes.PurchaseRequisition, "PurchaseRequisition.repx", "vw_Rpt_Procurement_PurchaseRequisition", () => new PurchaseRequisitionReport()),
        new(ReportModules.Procurement, ReportDocTypes.PurchaseOrder, "PurchaseOrder.repx", "vw_Rpt_Procurement_PurchaseOrder", () => new PurchaseOrderReport()),
        new(ReportModules.Procurement, ReportDocTypes.PurchaseInvoice, "PurchaseInvoice.repx", "vw_Rpt_Procurement_PurchaseInvoice", () => new PurchaseInvoiceReport()),
        new(ReportModules.Procurement, ReportDocTypes.PurchaseCreditNote, "PurchaseCreditNote.repx", "vw_Rpt_Procurement_PurchaseCreditNote", () => new PurchaseCreditNoteReport()),
        new(ReportModules.Procurement, ReportDocTypes.PurchaseDebitNote, "PurchaseDebitNote.repx", "vw_Rpt_Procurement_PurchaseDebitNote", () => new PurchaseDebitNoteReport()),

        // Inventory (9)
        new(ReportModules.Inventory, ReportDocTypes.GoodsReceipt, "GoodsReceipt.repx", "vw_Rpt_Inventory_GoodsReceipt", () => new GoodsReceiptReport()),
        new(ReportModules.Inventory, ReportDocTypes.MiscIssue, "MiscIssue.repx", "vw_Rpt_Inventory_MiscIssue", () => new MiscIssueReport()),
        new(ReportModules.Inventory, ReportDocTypes.MiscReceipt, "MiscReceipt.repx", "vw_Rpt_Inventory_MiscReceipt", () => new MiscReceiptReport()),
        new(ReportModules.Inventory, ReportDocTypes.Scrap, "Scrap.repx", "vw_Rpt_Inventory_Scrap", () => new ScrapReport()),
        new(ReportModules.Inventory, ReportDocTypes.StockAdjustment, "StockAdjustment.repx", "vw_Rpt_Inventory_StockAdjustment", () => new StockAdjustmentReport()),
        new(ReportModules.Inventory, ReportDocTypes.StockCount, "StockCount.repx", "vw_Rpt_Inventory_StockCount", () => new StockCountReport()),
        new(ReportModules.Inventory, ReportDocTypes.StockReturn, "StockReturn.repx", "vw_Rpt_Inventory_StockReturn", () => new StockReturnReport()),
        new(ReportModules.Inventory, ReportDocTypes.StockTransfer, "StockTransfer.repx", "vw_Rpt_Inventory_StockTransfer", () => new StockTransferReport()),
        new(ReportModules.Inventory, ReportDocTypes.VendorReturn, "VendorReturn.repx", "vw_Rpt_Inventory_VendorReturn", () => new VendorReturnReport()),

        // Production / Planning (7)
        new(ReportModules.Production, ReportDocTypes.WorkOrder, "WorkOrder.repx", "vw_Rpt_Production_WorkOrder", () => new WorkOrderReport()),
        new(ReportModules.Production, ReportDocTypes.MaterialIssue, "MaterialIssue.repx", "vw_Rpt_Production_MaterialIssue", () => new MaterialIssueReport()),
        new(ReportModules.Production, ReportDocTypes.DailyProduction, "DailyProduction.repx", "vw_Rpt_Production_DailyProduction", () => new DailyProductionReport()),
        new(ReportModules.Production, ReportDocTypes.FinishedGoodReceipt, "FinishedGoodReceipt.repx", "vw_Rpt_Production_FinishedGoodReceipt", () => new FinishedGoodReceiptReport()),
        new(ReportModules.Production, ReportDocTypes.WorkOrderTransfer, "WorkOrderTransfer.repx", "vw_Rpt_Production_WorkOrderTransfer", () => new WorkOrderTransferReport()),
        new(ReportModules.Production, ReportDocTypes.ProductionStockReturn, "StockReturn.repx", "vw_Rpt_Production_StockReturn", () => new ProductionStockReturnReport()),
        new(ReportModules.Production, ReportDocTypes.ProductionStockAdjustment, "StockAdjustment.repx", "vw_Rpt_Production_StockAdjustment", () => new ProductionStockAdjustmentReport())
    ];

    public static void ExportAllRepx(string reportsRootDirectory)
    {
        foreach (var entry in All)
        {
            var targetDir = Path.Combine(reportsRootDirectory, entry.Module, entry.DocType);
            Directory.CreateDirectory(targetDir);
            var targetPath = Path.Combine(targetDir, entry.RepxFileName);

            using var report = entry.CreateReport();
            report.SaveLayoutToXml(targetPath);
        }
    }
}
