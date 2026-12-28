using System.Data;
using System.Security.Claims;
using ErpWeb.Core.Services;

namespace ErpWeb.Core.Reporting;

public sealed class ReportOptionDto
{
    public string ReportName { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string Module { get; init; } = string.Empty;
    public string DocType { get; init; } = string.Empty;
    public bool IsCompanySpecific { get; init; }
    public string? CompanyCode { get; init; }
    public Guid? LayoutVersionId { get; init; }
    public bool IsDefault { get; init; }
    public string? LayoutScopeLabel { get; init; }
    public string ScopeLabel => LayoutScopeLabel ?? (IsCompanySpecific ? $"Company ({CompanyCode})" : "Standard");
}

public sealed record ResolvedReportTemplate(
    string Module,
    string DocType,
    string ReportName,
    bool IsCompanySpecific,
    string? CompanyCode,
    string FilePath);

public sealed record ReportDocumentKey(
    string DocumentNo,
    int? Revision = null,
    long? RecordId = null);

public sealed record ReportAuthorizedActor(
    int UserUid,
    string UserId,
    string CompanyCode,
    string BranchCode);

public sealed record ReportAuthorizationResult(
    bool Succeeded,
    ReportAuthorizedActor? Actor,
    string? ErrorMessage)
{
    public static ReportAuthorizationResult Allow(ReportAuthorizedActor actor) =>
        new(true, actor, null);

    public static ReportAuthorizationResult Deny(string message) =>
        new(false, null, message);
}

public enum ReportFailureKind
{
    None = 0,
    Forbidden,
    NotFound,
    InvalidRequest,
    NotConfigured,
    RenderError
}

public sealed class ReportDataRequest
{
    public required ReportDescriptor Descriptor { get; init; }
    public required ReportAuthorizedActor Actor { get; init; }
    public required ReportDocumentKey Key { get; init; }
    internal bool UseProtectedStarterView { get; init; }
}

public sealed class ReportDataResult
{
    public bool Succeeded { get; init; }
    public ReportFailureKind FailureKind { get; init; }
    public string? ErrorMessage { get; init; }
    public DataSet? DataSet { get; init; }
    public string DefaultDataMember { get; init; } = "Lines";
    public string DownloadFileName { get; init; } = "report.pdf";

    public static ReportDataResult Ok(DataSet dataSet, string downloadFileName, string defaultDataMember = "Lines") =>
        new()
        {
            Succeeded = true,
            FailureKind = ReportFailureKind.None,
            DataSet = dataSet,
            DefaultDataMember = defaultDataMember,
            DownloadFileName = downloadFileName
        };

    public static ReportDataResult Fail(ReportFailureKind kind, string message) =>
        new()
        {
            Succeeded = false,
            FailureKind = kind,
            ErrorMessage = message
        };
}

public sealed record ReportRenderOutput(
    byte[] PdfBytes,
    int PageCount,
    long ElapsedMilliseconds);

public sealed class ReportRenderException : Exception
{
    public ReportFailureKind FailureKind { get; }

    public ReportRenderException(ReportFailureKind kind, string message, Exception? inner = null)
        : base(message, inner)
    {
        FailureKind = kind;
    }
}

public interface IReportCatalogService
{
    Task<List<ReportOptionDto>> GetAvailableReportsAsync(
        string module,
        string docType,
        string companyCode,
        CancellationToken cancellationToken = default);

    Task<ResolvedReportTemplate?> ResolveTemplateAsync(
        string module,
        string docType,
        string companyCode,
        string reportName,
        bool isCompanySpecific,
        CancellationToken cancellationToken = default);
}

public interface IReportAuthorizationService
{
    Task<ReportAuthorizationResult> AuthorizePrintAsync(
        ClaimsPrincipal principal,
        ReportDescriptor descriptor,
        CancellationToken cancellationToken = default);
}

public interface IReportDataProvider
{
    string Module { get; }
    string DocType { get; }

    Task<ReportDataResult> LoadAsync(
        ReportDataRequest request,
        CancellationToken cancellationToken = default);
}

public interface IReportRenderService
{
    Task<ReportRenderOutput> RenderPdfAsync(
        ResolvedReportTemplate template,
        DataSet dataSet,
        string defaultDataMember,
        CancellationToken cancellationToken = default);
}
