using DevExpress.XtraReports.UI;

namespace ErpWeb.Report.Designs.Procurement.PurchaseOrder;

/// <summary>
/// Standard design-time DevExpress report for Purchase Order.
/// Open in Visual Studio 2026 Report Designer, bind design-time SqlDataSource to
/// <c>dbo.vw_Rpt_Procurement_PurchaseOrder</c> if needed, then save as XML .repx to:
/// <c>ErpWeb/Reports/Procurement/PurchaseOrder/PurchaseOrder.repx</c>
/// </summary>
public partial class PurchaseOrderReport : XtraReport
{
    public PurchaseOrderReport()
    {
        InitializeComponent();
    }
}
