namespace ErpWeb.UI.Components.Reporting;

public sealed record ReportPrintRequest(
    string Module,
    string DocType,
    string MenuCode,
    string DocumentNo,
    string? DisplayLabel = null,
    int? Revision = null,
    long? RecordId = null);
