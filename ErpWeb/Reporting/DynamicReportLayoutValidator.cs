using System.Security.Cryptography;
using ErpWeb.Core.Reporting;
using ErpWeb.Report.Reporting;

namespace ErpWeb.Reporting;

/// <summary>
/// Host-level validator for dynamic report .repx layouts.
/// Sanitizes XML through <see cref="DevExpressReportRenderService.LoadAndSanitizeRepxXml"/>
/// and computes a deterministic lowercase hex SHA-256 content stamp over the sanitized bytes.
/// </summary>
public sealed class DynamicReportLayoutValidator : IDynamicReportLayoutValidator
{
    public DynamicReportLayoutValidationResult ValidateAndHash(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return DynamicReportLayoutValidationResult.Fail("Report layout file path is required.");
        }

        try
        {
            var sanitizedBytes = DevExpressReportRenderService.LoadAndSanitizeRepxXml(filePath);
            var hash = SHA256.HashData(sanitizedBytes);
            return DynamicReportLayoutValidationResult.Ok(Convert.ToHexString(hash).ToLowerInvariant());
        }
        catch (ReportRenderException ex)
        {
            return DynamicReportLayoutValidationResult.Fail(ex.Message);
        }
        catch (Exception)
        {
            return DynamicReportLayoutValidationResult.Fail("Unable to validate the selected REPX layout.");
        }
    }
}
