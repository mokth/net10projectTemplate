using System.Data;
using System.Diagnostics;
using System.Xml;
using System.Xml.Linq;
using DevExpress.XtraReports.Security;
using DevExpress.XtraReports.UI;
using ErpWeb.Core.Reporting;

namespace ErpWeb.Report.Reporting;

/// <summary>
/// Hardened DevExpress XtraReport (.repx) PDF renderer compatible with VS 2026 Report Designer exports.
/// - Serializes DevExpress 26.1.3 engine calls behind a process-wide SemaphoreSlim(1, 1)
///   to avoid GDI+ font cache corruption observed under concurrent document generation.
/// - Pre-validates XML .repx files (size limit, DTD/XXE prohibition, XML serializer root, script denial).
/// - Strips design-time <c>&lt;ComponentStorage&gt;</c> / <c>SqlDataSource</c> XML in memory before
///   loading so developer SQL connections are never instantiated on the server.
/// - Preserves VS Designer <c>DataMember</c> names (e.g. <c>vw_Rpt_Sales_SalesOrder</c>) by aligning
///   the server-produced DataTable name before binding.
/// </summary>
public sealed class DevExpressReportRenderService : IReportRenderService
{
    public const int MaxTemplateBytes = 2 * 1024 * 1024; // 2 MiB
    public const int MaxPages = 120;
    public const int MaxPdfBytes = 16 * 1024 * 1024; // 16 MiB

    // DevExpress 26.1.x GDI+ font cache corrupted under concurrent document generation in earlier proof.
    private static readonly SemaphoreSlim EngineGate = new(1, 1);

    static DevExpressReportRenderService()
    {
        // Defense-in-depth: block all report script execution globally across the process.
        ScriptPermissionManager.GlobalInstance = new ScriptPermissionManager(ExecutionMode.Deny);
    }

    public async Task<ReportRenderOutput> RenderPdfAsync(
        ResolvedReportTemplate template,
        DataSet dataSet,
        string defaultDataMember,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(dataSet);

        var sanitizedXmlBytes = LoadAndSanitizeRepxXml(template.FilePath);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var token = deadline.Token;

        await EngineGate.WaitAsync(token);
        try
        {
            var stopwatch = Stopwatch.StartNew();

            using var xmlStream = new MemoryStream(sanitizedXmlBytes, writable: false);
            using var report = XtraReport.FromXmlStream(xmlStream, loadState: true);
            HardenAndBindReport(report, dataSet, defaultDataMember);

            await report.CreateDocumentAsync(token);
            token.ThrowIfCancellationRequested();

            var pages = report.Pages.Count;
            if (pages < 1 || pages > MaxPages)
            {
                throw new ReportRenderException(
                    ReportFailureKind.RenderError,
                    $"Report produced {pages} page(s), which exceeds the allowed limit of {MaxPages}.");
            }

            using var buffer = new BoundedMemoryStream(MaxPdfBytes);
            try
            {
                await report.ExportToPdfAsync(buffer, null, token);
            }
            catch (Exception ex) when (buffer.Overflowed && ex is not OperationCanceledException)
            {
                throw new ReportRenderException(
                    ReportFailureKind.RenderError,
                    $"Rendered PDF exceeded the {MaxPdfBytes / (1024 * 1024)} MB safety limit.",
                    ex);
            }

            token.ThrowIfCancellationRequested();
            if (buffer.Overflowed || buffer.Length < 5)
            {
                throw new ReportRenderException(
                    ReportFailureKind.RenderError,
                    "Rendered PDF was empty or exceeded size limits.");
            }

            return new ReportRenderOutput(buffer.ToByteArray(), pages, stopwatch.ElapsedMilliseconds);
        }
        finally
        {
            EngineGate.Release();
        }
    }

    public static byte[] LoadAndSanitizeRepxXml(string filePath)
    {
        if (!File.Exists(filePath))
        {
            throw new ReportRenderException(ReportFailureKind.NotFound, "Report template file was not found.");
        }

        var fileInfo = new FileInfo(filePath);
        if (fileInfo.Length <= 0 || fileInfo.Length > MaxTemplateBytes)
        {
            throw new ReportRenderException(
                ReportFailureKind.InvalidRequest,
                "Report template file is empty or exceeds the maximum supported size (2 MB).");
        }

        try
        {
            using var stream = File.OpenRead(filePath);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxTemplateBytes
            });

            var doc = XDocument.Load(reader, LoadOptions.None);
            var root = doc.Root;
            if (root is null || !string.Equals(root.Name.LocalName, "XtraReportsLayoutSerializer", StringComparison.Ordinal))
            {
                throw new ReportRenderException(
                    ReportFailureKind.InvalidRequest,
                    "Only XML-serialized DevExpress .repx report templates are supported.");
            }

            if (doc.Descendants().Any(e =>
                    string.Equals(e.Name.LocalName, "Scripts", StringComparison.OrdinalIgnoreCase)
                    || e.Attributes().Any(a =>
                        string.Equals(a.Name.LocalName, "ScriptsSource", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(a.Name.LocalName, "ScriptReferencesString", StringComparison.OrdinalIgnoreCase))))
            {
                throw new ReportRenderException(
                    ReportFailureKind.InvalidRequest,
                    "Report templates containing embedded scripts are not permitted.");
            }

            // Strip any design-time ComponentStorage (e.g. VS 2026 SqlDataSource / ObjectDataSource)
            // and #Ref DataSource attributes in memory so dev SQL connections are never instantiated.
            root.Elements()
                .Where(e => string.Equals(e.Name.LocalName, "ComponentStorage", StringComparison.OrdinalIgnoreCase))
                .Remove();

            foreach (var elem in doc.Descendants())
            {
                elem.Attributes()
                    .Where(a => string.Equals(a.Name.LocalName, "DataSource", StringComparison.OrdinalIgnoreCase))
                    .Remove();
            }

            using var outStream = new MemoryStream();
            doc.Save(outStream);
            return outStream.ToArray();
        }
        catch (ReportRenderException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new ReportRenderException(
                ReportFailureKind.InvalidRequest,
                "The report template is not a valid XML .repx file.",
                ex);
        }
    }

    private static void HardenAndBindReport(XtraReport report, DataSet dataSet, string defaultDataMember)
    {
        report.ScriptsSource = string.Empty;
        report.ScriptReferencesString = string.Empty;
        report.ComponentStorage.Clear();

        foreach (var control in report.AllControls<XRControl>())
        {
            var scripts = control.Scripts;
            if (scripts is null)
            {
                continue;
            }

            foreach (var prop in scripts.GetType().GetProperties())
            {
                if (prop.CanWrite && prop.PropertyType == typeof(string))
                {
                    prop.SetValue(scripts, string.Empty);
                }
            }
        }

        // If the .repx declares a VS Designer view DataMember (e.g. "vw_Rpt_Sales_SalesOrder")
        // that isn't already a table name, alias the primary Lines table to that exact DataMember
        // so both direct field bindings and CalculatedFields resolve natively without edits.
        var declaredMember = report.DataMember?.Trim();
        var primaryTableName = dataSet.Tables.Contains(defaultDataMember)
            ? defaultDataMember
            : (dataSet.Tables.Count > 0 ? dataSet.Tables[0].TableName : string.Empty);

        if (!string.IsNullOrWhiteSpace(declaredMember)
            && !IsValidDataMember(dataSet, declaredMember)
            && !declaredMember.Contains('.')
            && !string.IsNullOrEmpty(primaryTableName)
            && dataSet.Tables.Contains(primaryTableName))
        {
            dataSet.Tables[primaryTableName]!.TableName = declaredMember;
            primaryTableName = declaredMember;
        }

        report.DataSource = dataSet;

        if (string.IsNullOrWhiteSpace(report.DataMember)
            || !IsValidDataMember(dataSet, report.DataMember))
        {
            report.DataMember = primaryTableName;
        }

        // Bind any nested DetailReportBands to the same server-owned DataSet.
        foreach (var detailReport in report.AllControls<DetailReportBand>())
        {
            detailReport.DataSource = dataSet;
            if (!string.IsNullOrWhiteSpace(detailReport.DataMember)
                && !IsValidDataMember(dataSet, detailReport.DataMember))
            {
                detailReport.DataMember = primaryTableName;
            }
        }
    }

    private static bool IsValidDataMember(DataSet dataSet, string member)
    {
        if (dataSet.Tables.Contains(member))
        {
            return true;
        }

        // Support master-detail relation paths such as "Header.Header_Lines".
        var parts = member.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2
            && dataSet.Tables.Contains(parts[0])
            && dataSet.Relations.Contains(parts[1]))
        {
            return true;
        }

        return false;
    }

    private sealed class BoundedMemoryStream : Stream
    {
        private readonly MemoryStream _inner = new();
        private readonly int _maxBytes;

        public BoundedMemoryStream(int maxBytes) => _maxBytes = maxBytes;

        public bool Overflowed { get; private set; }
        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => _inner.CanWrite;
        public override long Length => _inner.Length;
        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }

        public byte[] ToByteArray() => _inner.ToArray();

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (_inner.Position + count > _maxBytes)
            {
                Overflowed = true;
                throw new InvalidOperationException("PDF output exceeded limit.");
            }

            _inner.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (_inner.Position + buffer.Length > _maxBytes)
            {
                Overflowed = true;
                throw new InvalidOperationException("PDF output exceeded limit.");
            }

            _inner.Write(buffer);
        }

        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void SetLength(long value)
        {
            if (value > _maxBytes)
            {
                Overflowed = true;
                throw new InvalidOperationException("PDF output exceeded limit.");
            }

            _inner.SetLength(value);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
