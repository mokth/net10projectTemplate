using System.Text.RegularExpressions;

namespace ErpWeb.Core.Reporting;

/// <summary>
/// Resolves runtime DevExpress XML (.repx) report templates from the predictable directory layout:
///   {ReportsRoot}/{Module}/{DocType}/*.repx                  (Standard reports)
///   {ReportsRoot}/{Module}/{DocType}/{CompanyCode}/*.repx    (Company-specific custom reports)
///
/// Reads live from disk on each request so deploying a new .repx takes effect immediately
/// without recompiling or restarting. Strictly enforces path-traversal protection and
/// cross-company isolation.
/// </summary>
public sealed class FileSystemReportCatalogService : IReportCatalogService
{
    private const string RepxExtension = ".repx";

    private static readonly Regex SafeCompanyRegex = new(@"^[A-Za-z0-9_-]{1,20}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex SafeReportNameRegex = new(@"^[A-Za-z0-9 _.-]{1,120}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly string _reportsRootFullPath;

    public FileSystemReportCatalogService(string reportsRootPath)
    {
        if (string.IsNullOrWhiteSpace(reportsRootPath))
        {
            throw new ArgumentException("Reports root path is required.", nameof(reportsRootPath));
        }

        _reportsRootFullPath = EnsureTrailingSeparator(Path.GetFullPath(reportsRootPath));
    }

    public Task<List<ReportOptionDto>> GetAvailableReportsAsync(
        string module,
        string docType,
        string companyCode,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!ReportRegistry.TryResolve(module, docType, out var descriptor))
        {
            return Task.FromResult(new List<ReportOptionDto>());
        }

        var normalizedCompany = NormalizeCompanyCode(companyCode);
        var results = new List<ReportOptionDto>();

        var docTypeDir = TryCombineUnderRoot(descriptor.Module, descriptor.DocType);
        if (docTypeDir is null)
        {
            return Task.FromResult(results);
        }

        // 1. Standard reports: Reports/{Module}/{DocType}/*.repx (top directory only — never recurse into other company folders!)
        if (Directory.Exists(docTypeDir))
        {
            foreach (var file in EnumerateRepxFiles(docTypeDir))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (!IsSafeReportName(name))
                {
                    continue;
                }

                results.Add(new ReportOptionDto
                {
                    ReportName = name,
                    DisplayName = name,
                    Module = descriptor.Module,
                    DocType = descriptor.DocType,
                    IsCompanySpecific = false,
                    CompanyCode = null
                });
            }
        }

        // 2. Logged-in company custom reports: Reports/{Module}/{DocType}/{CompanyCode}/*.repx
        if (normalizedCompany is not null)
        {
            var companyDir = TryCombineUnderRoot(descriptor.Module, descriptor.DocType, normalizedCompany);
            if (companyDir is not null && Directory.Exists(companyDir))
            {
                foreach (var file in EnumerateRepxFiles(companyDir))
                {
                    var name = Path.GetFileNameWithoutExtension(file);
                    if (!IsSafeReportName(name))
                    {
                        continue;
                    }

                    results.Add(new ReportOptionDto
                    {
                        ReportName = name,
                        DisplayName = name,
                        Module = descriptor.Module,
                        DocType = descriptor.DocType,
                        IsCompanySpecific = true,
                        CompanyCode = normalizedCompany
                    });
                }
            }
        }

        results.Sort((a, b) =>
        {
            var scopeCmp = a.IsCompanySpecific.CompareTo(b.IsCompanySpecific);
            return scopeCmp != 0
                ? scopeCmp
                : StringComparer.OrdinalIgnoreCase.Compare(a.DisplayName, b.DisplayName);
        });

        return Task.FromResult(results);
    }

    public Task<ResolvedReportTemplate?> ResolveTemplateAsync(
        string module,
        string docType,
        string companyCode,
        string reportName,
        bool isCompanySpecific,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!ReportRegistry.TryResolve(module, docType, out var descriptor))
        {
            return Task.FromResult<ResolvedReportTemplate?>(null);
        }

        var trimmedName = reportName?.Trim() ?? string.Empty;
        if (trimmedName.EndsWith(RepxExtension, StringComparison.OrdinalIgnoreCase))
        {
            trimmedName = trimmedName[..^RepxExtension.Length];
        }

        if (!IsSafeReportName(trimmedName))
        {
            return Task.FromResult<ResolvedReportTemplate?>(null);
        }

        string? normalizedCompany = null;
        string? targetDir;

        if (isCompanySpecific)
        {
            normalizedCompany = NormalizeCompanyCode(companyCode);
            if (normalizedCompany is null)
            {
                return Task.FromResult<ResolvedReportTemplate?>(null);
            }

            targetDir = TryCombineUnderRoot(descriptor.Module, descriptor.DocType, normalizedCompany);
        }
        else
        {
            targetDir = TryCombineUnderRoot(descriptor.Module, descriptor.DocType);
        }

        if (targetDir is null || !Directory.Exists(targetDir))
        {
            return Task.FromResult<ResolvedReportTemplate?>(null);
        }

        var expectedFileName = trimmedName + RepxExtension;
        var candidatePath = Path.GetFullPath(Path.Combine(targetDir, expectedFileName));

        // Verify the resolved file stays strictly inside targetDir (and inside _reportsRootFullPath).
        var targetDirWithSep = EnsureTrailingSeparator(Path.GetFullPath(targetDir));
        if (!candidatePath.StartsWith(_reportsRootFullPath, StringComparison.OrdinalIgnoreCase)
            || !candidatePath.StartsWith(targetDirWithSep, StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult<ResolvedReportTemplate?>(null);
        }

        if (!File.Exists(candidatePath))
        {
            return Task.FromResult<ResolvedReportTemplate?>(null);
        }

        // Reject reparse points / symlinks that could escape the Reports root.
        var attrs = File.GetAttributes(candidatePath);
        if ((attrs & FileAttributes.ReparsePoint) != 0)
        {
            return Task.FromResult<ResolvedReportTemplate?>(null);
        }

        return Task.FromResult<ResolvedReportTemplate?>(new ResolvedReportTemplate(
            descriptor.Module,
            descriptor.DocType,
            trimmedName,
            isCompanySpecific,
            normalizedCompany,
            candidatePath));
    }

    private static IEnumerable<string> EnumerateRepxFiles(string directoryPath)
    {
        return Directory.EnumerateFiles(directoryPath, "*.repx", SearchOption.TopDirectoryOnly)
            .Where(path =>
                string.Equals(Path.GetExtension(path), RepxExtension, StringComparison.OrdinalIgnoreCase)
                && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0);
    }

    private string? TryCombineUnderRoot(params string[] segments)
    {
        var path = _reportsRootFullPath;
        foreach (var segment in segments)
        {
            if (string.IsNullOrWhiteSpace(segment)
                || segment.Contains("..", StringComparison.Ordinal)
                || segment.IndexOfAny(['/', '\\', ':']) >= 0)
            {
                return null;
            }

            path = Path.Combine(path, segment);
        }

        var fullPath = Path.GetFullPath(path);
        var fullWithSep = EnsureTrailingSeparator(fullPath);
        if (!fullWithSep.StartsWith(_reportsRootFullPath, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return fullPath;
    }

    private static string? NormalizeCompanyCode(string? companyCode)
    {
        if (string.IsNullOrWhiteSpace(companyCode))
        {
            return null;
        }

        var trimmed = companyCode.Trim();
        return SafeCompanyRegex.IsMatch(trimmed) ? trimmed : null;
    }

    private static bool IsSafeReportName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        if (name.Contains("..", StringComparison.Ordinal)
            || name.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0
            || name.StartsWith('.')
            || name.EndsWith('.'))
        {
            return false;
        }

        return SafeReportNameRegex.IsMatch(name);
    }

    private static string EnsureTrailingSeparator(string path)
    {
        return path.EndsWith(Path.DirectorySeparatorChar)
            ? path
            : path + Path.DirectorySeparatorChar;
    }
}
