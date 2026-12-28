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
        var paperKind = layout.PaperKind switch
        {
            "A5" => DXPaperKind.A5,
            "Letter" => DXPaperKind.Letter,
            "Legal" => DXPaperKind.Legal,
            _ => DXPaperKind.A4
        };
        var report = new XtraReport { DisplayName=layout.Title, PaperKind=paperKind,
            Landscape=layout.Landscape == true,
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
                        "XRLabel"=>BuildLabel(c),
                        "XRLine"=>BuildLine(c),
                        "XRPageInfo"=>BuildPageInfo(c),
                        _=>throw new InvalidDataException("Unsupported report control.")
                    };
                    control.Name=c.Name; control.LocationFloat=new PointFloat(c.X,c.Y); control.SizeF=new SizeF(c.Width,c.Height);
                    if(c.FontSize is float font)
                    {
                        var style = DXFontStyle.Regular;
                        if (c.Bold) style |= DXFontStyle.Bold;
                        if (c.Italic == true) style |= DXFontStyle.Italic;
                        if (c.Underline == true) style |= DXFontStyle.Underline;
                        control.Font=new DXFont(c.FontFamily ?? "Arial", font, style);
                    }
                    if(c.Alignment is not null) control.TextAlignment=Enum.Parse<TextAlignment>(c.Alignment);
                    if(c.ForeArgb is int fore) control.ForeColor=Color.FromArgb(fore);
                    if(c.BackArgb is int back) control.BackColor=Color.FromArgb(back);
                    if(c.Borders is not null && Enum.TryParse<BorderSide>(c.Borders, true, out var borders))
                    {
                        control.Borders = borders;
                        if (c.BorderArgb is int borderColor) control.BorderColor = Color.FromArgb(borderColor);
                        if (c.BorderWidth is float borderWidth) control.BorderWidth = borderWidth;
                    }
                    if(c.Expression is not null)
                        control.ExpressionBindings.Add(new ExpressionBinding("BeforePrint","Text",c.Expression));
                    else if(c.Field is not null)
                        control.ExpressionBindings.Add(new ExpressionBinding("BeforePrint","Text","["+c.Field+"]"));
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

    private static XRLabel BuildLabel(ReportLayoutControl c)
    {
        var label = new XRLabel { Text = c.Text ?? string.Empty, TextFormatString = c.Format ?? string.Empty };
        if (c.SummaryRunning is not null && Enum.TryParse<SummaryRunning>(c.SummaryRunning, true, out var running) && running != SummaryRunning.None)
        {
            label.Summary.Running = running;
            if (c.SummaryFunc is not null && Enum.TryParse<SummaryFunc>(c.SummaryFunc, true, out var func))
                label.Summary.Func = func;
        }
        return label;
    }

    private static XRLine BuildLine(ReportLayoutControl c)
    {
        var line = new XRLine();
        if (c.LineDirection is not null && Enum.TryParse<LineDirection>(c.LineDirection, true, out var dir))
            line.LineDirection = dir;
        if (c.LineWidth is float width)
            line.LineWidth = width;
        if (c.LineStyle is not null && Enum.TryParse<DXDashStyle>(c.LineStyle, true, out var style))
            line.LineStyle = style;
        return line;
    }

    private static XRPageInfo BuildPageInfo(ReportLayoutControl c)
    {
        var info = new XRPageInfo { TextFormatString = c.Format ?? string.Empty };
        if (c.PageInfo is not null && Enum.TryParse<PageInfo>(c.PageInfo, true, out var mode))
            info.PageInfo = mode;
        return info;
    }
}
