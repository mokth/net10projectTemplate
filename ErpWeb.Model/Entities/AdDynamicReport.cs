namespace ErpWeb.Model.Entities;

/// <summary>
/// Company-owned dynamic SQL view report definition.
/// Execution is always branch-scoped at runtime under the dedicated read-only SQL identity.
/// </summary>
public sealed class AdDynamicReport
{
    public string CompanyCode { get; set; } = string.Empty;

    public string ReportId { get; set; } = string.Empty;

    public string ReportName { get; set; } = string.Empty;

    public string Module { get; set; } = string.Empty;

    public string SqlViewName { get; set; } = string.Empty;

    public string? ReportFile { get; set; }

    public string PolicyJson { get; set; } = string.Empty;

    public bool IsEnabled { get; set; }

    public string? ApprovedSourceStamp { get; set; }

    public int ModifiedByUid { get; set; }

    public DateTime ModifiedUtc { get; set; }

    public byte[] RowVersion { get; set; } = [];
}
