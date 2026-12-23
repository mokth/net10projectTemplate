using DevExpress.XtraReports.UI;

namespace ErpWeb.Report.Designs.Production.DailyProduction;

/// <summary>
/// Standard design-time DevExpress report for Daily Production.
/// Open in Visual Studio 2026 Report Designer, bind design-time SqlDataSource to
/// <c>dbo.vw_Rpt_Production_DailyProduction</c> if needed, then save as XML .repx to:
/// <c>ErpWeb/Reports/Production/DailyProduction/DailyProduction.repx</c>
/// </summary>
public partial class DailyProductionReport : XtraReport
{
    public DailyProductionReport()
    {
        InitializeComponent();
    }
}
