using System.Data;
using System.Drawing;
using DevExpress.Drawing;
using DevExpress.Drawing.Printing;
using DevExpress.Utils;
using DevExpress.XtraPrinting;
using DevExpress.XtraReports.UI;
using ErpWeb.Core.Reporting;

namespace ErpWeb.Report.Reporting;

// Fixed constructors only; no LoadLayout / native XML deserialization of
// user-managed layouts. The server owns the copy mark, not the stored profile.
internal static class ReportLayoutBuilder
{
    public static XtraReport Build(ReportLayoutDocument layout, DataSet data, ReportLayoutRenderMark mark)
    {
        layout = ReportLayoutCodec.Validate(layout, layout.Target);
        var text = mark switch { ReportLayoutRenderMark.Sample => "SAMPLE / DESIGN PREVIEW", ReportLayoutRenderMark.Draft => "DRAFT", ReportLayoutRenderMark.CurrentCopy => "CURRENT COPY", _ => throw new InvalidDataException("Unknown copy marking.") };
        var report = new XtraReport { DisplayName=layout.Title, PaperKind=DXPaperKind.A4,
            Font=new DXFont("Arial",9f,DXFontStyle.Regular),
            Margins=new DXMargins(layout.Left,layout.Right,layout.Top,layout.Bottom), DataSource=data, DataMember="Lines" };
        try
        {
            foreach (var b in layout.Bands)
            {
                Band band=b.Kind switch
                {
                    "TopMarginBand"=>new TopMarginBand(), "BottomMarginBand"=>new BottomMarginBand(),
                    "ReportHeaderBand"=>new ReportHeaderBand(), "PageHeaderBand"=>new PageHeaderBand(),
                    "DetailBand"=>new DetailBand(), "ReportFooterBand"=>new ReportFooterBand(), "PageFooterBand"=>new PageFooterBand(),
                    _=>throw new InvalidDataException("Unsupported report band.")
                };
                band.Name=b.Name; band.HeightF=b.Height; band.KeepTogether=b.KeepTogether;
                foreach(var c in b.Controls)
                {
                    XRControl control=c.Kind switch
                    {
                        "XRLabel"=>new XRLabel { Text=c.Text??string.Empty, TextFormatString=c.Format??string.Empty },
                        "XRLine"=>new XRLine(), "XRPageInfo"=>new XRPageInfo { TextFormatString=c.Format??string.Empty },
                        _=>throw new InvalidDataException("Unsupported report control.")
                    };
                    control.Name=c.Name; control.LocationFloat=new PointFloat(c.X,c.Y); control.SizeF=new SizeF(c.Width,c.Height);
                    if(c.FontSize is float font) control.Font=new DXFont("Arial",font,c.Bold?DXFontStyle.Bold:DXFontStyle.Regular);
                    if(c.Alignment is not null) control.TextAlignment=Enum.Parse<TextAlignment>(c.Alignment);
                    if(c.ForeArgb is int fore) control.ForeColor=Color.FromArgb(fore);
                    if(c.BackArgb is int back) control.BackColor=Color.FromArgb(back);
                    if(c.Field is not null) control.ExpressionBindings.Add(new ExpressionBinding("BeforePrint","Text","["+c.Field+"]"));
                    band.Controls.Add(control);
                }
                if (band is PageFooterBand)
                {
                    band.Controls.Add(new XRLabel { Name="ServerCopyMark", Text=text, LocationFloat=new PointFloat(0,2), SizeF=new SizeF(500,18),
                        Font=new DXFont("Arial",9,DXFontStyle.Bold), ForeColor=Color.Black, TextAlignment=TextAlignment.TopLeft });
                }
                report.Bands.Add(band);
            }
            return report;
        }
        catch { report.Dispose(); throw; }
    }
}
