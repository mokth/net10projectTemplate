using DevExpress.XtraReports.UI;

namespace ErpWeb.Report.Designs.Sales.SalesOrder;

/// <summary>
/// Standard design-time DevExpress report for Sales Order.
/// Open in Visual Studio 2026 Report Designer, bind design-time SqlDataSource to
/// <c>dbo.vw_Rpt_Sales_SalesOrder</c> if needed, then save as XML .repx to:
/// <c>ErpWeb/Reports/Sales/SalesOrder/SalesOrder.repx</c>
/// </summary>
public partial class SalesOrderReport : XtraReport
{
    public SalesOrderReport()
    {
        InitializeComponent();
    }
}
