using System.Data;

namespace ErpWeb.Core.Reporting;

public enum ReportLayoutRenderMark { Sample, Draft, CurrentCopy }

public interface IReportLayoutRenderer
{
    Task<ReportRenderOutput> RenderLayoutPdfAsync(ReportLayoutDocument layout, DataSet data,
        ReportLayoutRenderMark mark, CancellationToken cancellationToken = default);
}
