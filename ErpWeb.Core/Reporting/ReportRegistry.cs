using ErpWeb.Core.Menus;

namespace ErpWeb.Core.Reporting;

public static class ReportModules
{
    public const string Inventory = "Inventory";
    public const string Sales = "Sales";
    public const string Procurement = "Procurement";
    public const string Production = "Production";
    public const string Qa = "QA";
    public const string SubCon = "SubCon";
}

public static class ReportDocTypes
{
    // Inventory
    public const string GoodsReceipt = "GoodsReceipt";
    public const string MiscIssue = "MiscIssue";
    public const string MiscReceipt = "MiscReceipt";
    public const string Scrap = "Scrap";
    public const string StockAdjustment = "StockAdjustment";
    public const string StockCount = "StockCount";
    public const string StockReturn = "StockReturn";
    public const string StockTransfer = "StockTransfer";
    public const string VendorReturn = "VendorReturn";

    // Sales
    public const string Quotation = "Quotation";
    public const string SalesOrder = "SalesOrder";
    public const string DeliveryRequest = "DeliveryRequest";
    public const string DeliveryOrder = "DeliveryOrder";
    public const string Invoice = "Invoice";
    public const string CreditNote = "CreditNote";
    public const string DebitNote = "DebitNote";

    // Procurement
    public const string PurchaseRequisition = "PurchaseRequisition";
    public const string PurchaseOrder = "PurchaseOrder";
    public const string PurchaseInvoice = "PurchaseInvoice";
    public const string PurchaseCreditNote = "PurchaseCreditNote";
    public const string PurchaseDebitNote = "PurchaseDebitNote";
    public const string SelfBilledInvoice = "SelfBilledInvoice";
    public const string SelfBilledCreditNote = "SelfBilledCreditNote";
    public const string SelfBilledDebitNote = "SelfBilledDebitNote";
    public const string Sourcing = "Sourcing";

    // Production / Planning
    public const string WorkOrder = "WorkOrder";
    public const string MaterialIssue = "MaterialIssue";
    public const string DailyProduction = "DailyProduction";
    public const string FinishedGoodReceipt = "FinishedGoodReceipt";
    public const string WorkOrderTransfer = "WorkOrderTransfer";
    public const string ProductionStockReturn = "StockReturn";
    public const string ProductionStockAdjustment = "StockAdjustment";

    // QA
    public const string QualityCase = "QualityCase";

    // SubCon
    public const string SendOut = "SendOut";
    public const string ReceiveBack = "ReceiveBack";
}

public sealed record ReportDescriptor(
    string Module,
    string DocType,
    string MenuCode,
    string DisplayName,
    bool RequiresRevision = false,
    string? RequiredMonetaryPermission = null,
    bool RequiresCanViewPriceClaim = false,
    bool RequiresServiceRowAuthorization = false)
{
    /// <summary>
    /// Standard SQL Server view name for support-maintained report datasets (e.g. <c>vw_Rpt_Sales_SalesOrder</c>).
    /// Support staff can alter or add columns in this view via SSMS without recompiling the app.
    /// </summary>
    public string SqlViewName => $"vw_Rpt_{Module}_{DocType}";
}

/// <summary>
/// Canonical allowlist of every printable transaction document type across all six ERP modules.
/// Both the catalog service and HTTP endpoints validate (Module, DocType) against this registry
/// so untrusted path segments or mismatched menu permissions can never enter the pipeline.
/// </summary>
public static class ReportRegistry
{
    private static readonly ReportDescriptor[] AllDescriptors =
    [
        // Inventory (9)
        new(ReportModules.Inventory, ReportDocTypes.GoodsReceipt, MenuCodes.InventoryGoodsReceipt, "Goods Receipt"),
        new(ReportModules.Inventory, ReportDocTypes.MiscIssue, MenuCodes.InventoryMiscIssue, "Miscellaneous Issue"),
        new(ReportModules.Inventory, ReportDocTypes.MiscReceipt, MenuCodes.InventoryMiscReceipt, "Miscellaneous Receipt"),
        new(ReportModules.Inventory, ReportDocTypes.Scrap, MenuCodes.InventoryScrap, "Scrap"),
        new(ReportModules.Inventory, ReportDocTypes.StockAdjustment, MenuCodes.InventoryStockAdjustment, "Stock Adjustment"),
        new(ReportModules.Inventory, ReportDocTypes.StockCount, MenuCodes.InventoryStockCount, "Stock Count"),
        new(ReportModules.Inventory, ReportDocTypes.StockReturn, MenuCodes.InventoryStockReturn, "Stock Return"),
        new(ReportModules.Inventory, ReportDocTypes.StockTransfer, MenuCodes.InventoryStockTransfer, "Stock Transfer"),
        new(ReportModules.Inventory, ReportDocTypes.VendorReturn, MenuCodes.InventoryVendorReturn, "Vendor Return"),

        // Sales (7)
        new(ReportModules.Sales, ReportDocTypes.Quotation, MenuCodes.SalesQuotation, "Sales Quotation", RequiresRevision: true),
        new(ReportModules.Sales, ReportDocTypes.SalesOrder, MenuCodes.SalesOrder, "Sales Order", RequiresRevision: true),
        new(ReportModules.Sales, ReportDocTypes.DeliveryRequest, MenuCodes.SalesDeliveryRequest, "Delivery Request"),
        new(ReportModules.Sales, ReportDocTypes.DeliveryOrder, MenuCodes.SalesDeliveryOrder, "Delivery Order"),
        new(ReportModules.Sales, ReportDocTypes.Invoice, MenuCodes.SalesInvoice, "Sales Invoice",
            RequiredMonetaryPermission: PermissionCodes.ViewPrice, RequiresCanViewPriceClaim: true),
        new(ReportModules.Sales, ReportDocTypes.CreditNote, MenuCodes.SalesCreditNote, "Sales Credit Note", RequiresServiceRowAuthorization: true),
        new(ReportModules.Sales, ReportDocTypes.DebitNote, MenuCodes.SalesDebitNote, "Sales Debit Note", RequiresServiceRowAuthorization: true),

        // Procurement (9)
        new(ReportModules.Procurement, ReportDocTypes.PurchaseRequisition, MenuCodes.PurchaseRequisition, "Purchase Requisition", RequiresServiceRowAuthorization: true),
        new(ReportModules.Procurement, ReportDocTypes.PurchaseOrder, MenuCodes.PurchaseOrder, "Purchase Order",
            RequiresRevision: true, RequiredMonetaryPermission: PermissionCodes.ViewCost, RequiresServiceRowAuthorization: true),
        new(ReportModules.Procurement, ReportDocTypes.PurchaseInvoice, MenuCodes.PurchaseInvoice, "Purchase Invoice"),
        new(ReportModules.Procurement, ReportDocTypes.PurchaseCreditNote, MenuCodes.PurchaseCreditNote, "Purchase Credit Note", RequiresServiceRowAuthorization: true),
        new(ReportModules.Procurement, ReportDocTypes.PurchaseDebitNote, MenuCodes.PurchaseDebitNote, "Purchase Debit Note", RequiresServiceRowAuthorization: true),
        new(ReportModules.Procurement, ReportDocTypes.SelfBilledInvoice, MenuCodes.PurchaseSbInvoice, "Self-Billed Invoice"),
        new(ReportModules.Procurement, ReportDocTypes.SelfBilledCreditNote, MenuCodes.PurchaseSbCreditNote, "Self-Billed Credit Note", RequiresServiceRowAuthorization: true),
        new(ReportModules.Procurement, ReportDocTypes.SelfBilledDebitNote, MenuCodes.PurchaseSbDebitNote, "Self-Billed Debit Note", RequiresServiceRowAuthorization: true),
        new(ReportModules.Procurement, ReportDocTypes.Sourcing, MenuCodes.PurchaseSourcing, "Purchase Sourcing"),

        // Production / Planning (7)
        new(ReportModules.Production, ReportDocTypes.WorkOrder, MenuCodes.PlanningWorkOrder, "Work Order"),
        new(ReportModules.Production, ReportDocTypes.MaterialIssue, MenuCodes.PlanningMaterialIssue, "Material Issue"),
        new(ReportModules.Production, ReportDocTypes.DailyProduction, MenuCodes.PlanningDailyProduction, "Daily Production"),
        new(ReportModules.Production, ReportDocTypes.FinishedGoodReceipt, MenuCodes.PlanningFinishedGoodReceipt, "Finished Good Receipt"),
        new(ReportModules.Production, ReportDocTypes.WorkOrderTransfer, MenuCodes.PlanningWorkOrderTransfer, "Work Order Transfer"),
        new(ReportModules.Production, ReportDocTypes.ProductionStockReturn, MenuCodes.PlanningStockReturn, "Production Stock Return"),
        new(ReportModules.Production, ReportDocTypes.ProductionStockAdjustment, MenuCodes.PlanningStockAdjustment, "Production Stock Adjustment"),

        // QA (1)
        new(ReportModules.Qa, ReportDocTypes.QualityCase, MenuCodes.QualityWorkbench, "Quality Case"),

        // SubCon (2)
        new(ReportModules.SubCon, ReportDocTypes.SendOut, MenuCodes.SubconSendOut, "Subcon Send Out"),
        new(ReportModules.SubCon, ReportDocTypes.ReceiveBack, MenuCodes.SubconReceiveBack, "Subcon Receive Back")
    ];

    private static readonly Dictionary<(string Module, string DocType), ReportDescriptor> ByModuleAndDocType =
        AllDescriptors.ToDictionary(
            d => (d.Module, d.DocType),
            new ModuleDocTypeComparer());

    private static readonly Dictionary<string, ReportDescriptor> ByMenuCode =
        AllDescriptors.ToDictionary(d => d.MenuCode, StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<ReportDescriptor> All => AllDescriptors;

    public static bool TryResolve(string? module, string? docType, out ReportDescriptor descriptor)
    {
        if (string.IsNullOrWhiteSpace(module) || string.IsNullOrWhiteSpace(docType))
        {
            descriptor = default!;
            return false;
        }

        return ByModuleAndDocType.TryGetValue((module.Trim(), docType.Trim()), out descriptor!);
    }

    public static bool TryResolveByMenuCode(string? menuCode, out ReportDescriptor descriptor)
    {
        if (string.IsNullOrWhiteSpace(menuCode))
        {
            descriptor = default!;
            return false;
        }

        return ByMenuCode.TryGetValue(menuCode.Trim(), out descriptor!);
    }

    private sealed class ModuleDocTypeComparer : IEqualityComparer<(string Module, string DocType)>
    {
        public bool Equals((string Module, string DocType) x, (string Module, string DocType) y) =>
            string.Equals(x.Module, y.Module, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.DocType, y.DocType, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Module, string DocType) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Module),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.DocType));
    }
}
