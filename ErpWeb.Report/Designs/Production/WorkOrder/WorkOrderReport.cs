using DevExpress.XtraReports.UI;

namespace ErpWeb.Report.Designs.Production.WorkOrder;

/// <summary>
/// Standard design-time DevExpress report for Work Order.
/// Open in Visual Studio 2026 Report Designer, bind design-time SqlDataSource to
/// <c>dbo.vw_Rpt_Production_WorkOrder</c> if needed, then save as XML .repx to:
/// <c>ErpWeb/Reports/Production/WorkOrder/WorkOrder.repx</c>
/// </summary>
public partial class WorkOrderReport : XtraReport
{
    public WorkOrderReport()
    {
        InitializeComponent();
    }
}
