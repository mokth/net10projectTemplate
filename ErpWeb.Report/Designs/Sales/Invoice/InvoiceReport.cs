using DevExpress.XtraReports.UI;

namespace ErpWeb.Report.Designs.Sales.Invoice;

/// <summary>
/// Standard design-time DevExpress report for Sales Invoice.
/// Open in Visual Studio 2026 Report Designer, bind design-time SqlDataSource to
/// <c>dbo.vw_Rpt_Sales_Invoice</c> if needed, then save as XML .repx to:
/// <c>ErpWeb/Reports/Sales/Invoice/Invoice.repx</c>
/// </summary>
public partial class InvoiceReport : XtraReport
{
    public InvoiceReport()
    {
        InitializeComponent();
    }
}
