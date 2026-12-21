using DevExpress.XtraReports.UI;

namespace ErpWeb.Report.Designs.Inventory.StockCount;

/// <summary>
/// Standard design-time DevExpress report for Stock Count.
/// Open in Visual Studio 2026 Report Designer, bind design-time SqlDataSource to
/// <c>dbo.vw_Rpt_Inventory_StockCount</c> if needed, then save as XML .repx to:
/// <c>ErpWeb/Reports/Inventory/StockCount/StockCount.repx</c>
/// </summary>
public partial class StockCountReport : XtraReport
{
    public StockCountReport()
    {
        InitializeComponent();
    }
}
