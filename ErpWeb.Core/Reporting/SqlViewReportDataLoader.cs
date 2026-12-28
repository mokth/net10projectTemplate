using System.Data;
using System.Text.RegularExpressions;
using ErpWeb.Model.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Reporting;

public interface ISqlViewReportDataLoader
{
    /// <summary>
    /// Attempts to load report data directly from <c>dbo.vw_Rpt_{Module}_{DocType}</c>.
    /// Returns <see langword="null"/> if the SQL view does not exist in the database (allowing fallback to the C# DTO provider).
    /// Any columns added by support staff to the SQL view automatically appear in the returned DataSet without recompiling.
    /// </summary>
    Task<ReportDataResult?> TryLoadFromViewAsync(
        ReportDataRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Hardened, parameterized SQL view loader for support-maintained reporting views (<c>dbo.vw_Rpt_*</c>).
/// - View names are strictly allowlisted from <see cref="ReportRegistry"/> (never client input).
/// - Every query filters by server-resolved <c>@CompanyCode</c> and <c>@BranchCode</c> plus exact document key.
/// - Limits rows (max 2,000) and command timeout (30s) to guard against accidental Cartesian joins.
/// - Populates both <c>Lines</c> (all view rows) and <c>Header</c> (first row) tables in the DataSet so both
///   flat and master-detail DevExpress <c>.repx</c> templates work immediately.
/// </summary>
public sealed class SqlViewReportDataLoader : ISqlViewReportDataLoader
{
    public const int MaxRows = 2000;
    public const int CommandTimeoutSeconds = 30;

    private static readonly Regex SafeViewNameRegex = new(@"^vw_Rpt(?:Layout)?_[A-Za-z]+_[A-Za-z]+$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly IDbContextFactory<AppDbContext> _dbFactory;

    public SqlViewReportDataLoader(IDbContextFactory<AppDbContext> dbFactory)
    {
        _dbFactory = dbFactory;
    }

    public async Task<ReportDataResult?> TryLoadFromViewAsync(
        ReportDataRequest request,
        CancellationToken cancellationToken = default)
    {
        var viewName = request.UseProtectedStarterView && ReportLayoutCodec.HasProtectedStarter(request.Descriptor.Module,request.Descriptor.DocType)
            ? $"vw_RptLayout_{request.Descriptor.Module}_{request.Descriptor.DocType}" : request.Descriptor.SqlViewName;
        if (!SafeViewNameRegex.IsMatch(viewName))
        {
            return null;
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        if (!db.Database.IsSqlServer())
        {
            return null;
        }

        var connString = db.Database.GetConnectionString();
        if (string.IsNullOrWhiteSpace(connString))
        {
            return null;
        }

        await using var conn = new SqlConnection(connString);
        await conn.OpenAsync(cancellationToken);

        // 1. Check whether dbo.<viewName> exists and inspect its exposed column names.
        var columns = await GetViewColumnsAsync(conn, viewName, cancellationToken);
        if (columns.Count == 0)
        {
            // View not created yet -> let caller fall back to C# DTO provider.
            return null;
        }

        if (!columns.Contains("CompanyCode") || !columns.Contains("BranchCode"))
        {
            return ReportDataResult.Fail(
                ReportFailureKind.NotConfigured,
                $"SQL view dbo.{viewName} must expose CompanyCode and BranchCode columns for tenant isolation.");
        }

        // 2. Build strictly parameterized WHERE clause using server-resolved tenant scope + document key.
        var whereClauses = new List<string>
        {
            "[CompanyCode] = @CompanyCode",
            "[BranchCode] = @BranchCode"
        };

        await using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = CommandTimeoutSeconds;
        cmd.Parameters.Add(new SqlParameter("@CompanyCode", SqlDbType.NVarChar, 20) { Value = request.Actor.CompanyCode });
        cmd.Parameters.Add(new SqlParameter("@BranchCode", SqlDbType.NVarChar, 20) { Value = request.Actor.BranchCode });

        var hasDocumentNoCol = columns.Contains("DocumentNo");
        var hasRecordIdCol = columns.Contains("RecordId");

        if (hasDocumentNoCol && !string.IsNullOrWhiteSpace(request.Key.DocumentNo))
        {
            whereClauses.Add("[DocumentNo] = @DocumentNo");
            cmd.Parameters.Add(new SqlParameter("@DocumentNo", SqlDbType.NVarChar, 64) { Value = request.Key.DocumentNo.Trim() });
        }
        else if (hasRecordIdCol && request.Key.RecordId.HasValue)
        {
            whereClauses.Add("[RecordId] = @RecordId");
            cmd.Parameters.Add(new SqlParameter("@RecordId", SqlDbType.BigInt) { Value = request.Key.RecordId.Value });
        }
        else
        {
            return ReportDataResult.Fail(
                ReportFailureKind.NotConfigured,
                $"SQL view dbo.{viewName} must expose a DocumentNo or RecordId column matching the document key.");
        }

        if (request.Descriptor.RequiresRevision)
        {
            if (!columns.Contains("Revision"))
            {
                return ReportDataResult.Fail(
                    ReportFailureKind.NotConfigured,
                    $"SQL view dbo.{viewName} must expose a Revision column for {request.Descriptor.DisplayName}.");
            }

            if (request.Key.Revision is null)
            {
                return ReportDataResult.Fail(ReportFailureKind.InvalidRequest, $"Revision is required for {request.Descriptor.DisplayName}.");
            }

            whereClauses.Add("[Revision] = @Revision");
            cmd.Parameters.Add(new SqlParameter("@Revision", SqlDbType.Int) { Value = request.Key.Revision.Value });
        }

        var orderBy = columns.Contains("Line")
            ? " ORDER BY [Line]"
            : columns.Contains("LineNo")
                ? " ORDER BY [LineNo]"
                : string.Empty;

        // Safe because viewName is validated against ^vw_Rpt(?:Layout)?_[A-Za-z]+_[A-Za-z]+$ from ReportRegistry.
        cmd.CommandText = $"SELECT TOP ({MaxRows + 1}) * FROM [dbo].[{viewName}] WHERE {string.Join(" AND ", whereClauses)}{orderBy};";

        var linesTable = new DataTable("Lines");
        await using (var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken))
        {
            linesTable.Load(reader);
        }

        if (linesTable.Rows.Count == 0)
        {
            linesTable.Dispose();
            return ReportDataResult.Fail(ReportFailureKind.NotFound, $"{request.Descriptor.DisplayName} was not found.");
        }

        if (linesTable.Rows.Count > MaxRows)
        {
            linesTable.Dispose();
            return ReportDataResult.Fail(
                ReportFailureKind.RenderError,
                $"SQL view dbo.{viewName} returned more than {MaxRows} rows. Check join conditions in the view.");
        }

        // Remove any raw binary/timestamp columns (e.g. RowVersion) if accidentally included in SELECT *
        var binaryCols = linesTable.Columns.Cast<DataColumn>()
            .Where(c => c.DataType == typeof(byte[]))
            .ToList();
        foreach (var col in binaryCols)
        {
            linesTable.Columns.Remove(col);
        }

        var ds = BuildDataSetFromViewTable(request.Descriptor, linesTable);
        var downloadName = $"{ToKebab(request.Descriptor.DocType)}.pdf";
        return ReportDataResult.Ok(ds, downloadName, defaultDataMember: "Lines");
    }

    internal static DataSet BuildDataSetFromViewTable(ReportDescriptor descriptor, DataTable linesTable)
    {
        var ds = new DataSet($"{descriptor.Module}_{descriptor.DocType}_Report");
        linesTable.TableName = "Lines";

        // Build a 1-row Header table mirroring the first row so master-detail templates bound to "Header"
        // and flat templates bound to "Lines" both work seamlessly with any view columns.
        var headerTable = linesTable.Clone();
        headerTable.TableName = "Header";
        headerTable.ImportRow(linesTable.Rows[0]);

        ds.Tables.Add(headerTable);
        ds.Tables.Add(linesTable);

        if (headerTable.Columns.Contains("DocumentNo") && linesTable.Columns.Contains("DocumentNo"))
        {
            ds.Relations.Add(new DataRelation(
                "Header_Lines",
                headerTable.Columns["DocumentNo"]!,
                linesTable.Columns["DocumentNo"]!,
                createConstraints: false));
        }

        return ds;
    }

    private static async Task<HashSet<string>> GetViewColumnsAsync(
        SqlConnection conn,
        string viewName,
        CancellationToken ct)
    {
        const string sql = """
            SELECT c.name
            FROM sys.views v
            INNER JOIN sys.schemas s ON s.schema_id = v.schema_id
            INNER JOIN sys.columns c ON c.object_id = v.object_id
            WHERE s.name = N'dbo'
              AND v.name = @ViewName;
            """;

        await using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = CommandTimeoutSeconds;
        cmd.CommandText = sql;
        cmd.Parameters.Add(new SqlParameter("@ViewName", SqlDbType.NVarChar, 128) { Value = viewName });

        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            cols.Add(reader.GetString(0));
        }

        return cols;
    }

    private static string ToKebab(string pascal)
    {
        if (string.IsNullOrWhiteSpace(pascal))
        {
            return "document";
        }

        return Regex.Replace(pascal, "([a-z])([A-Z])", "$1-$2").ToLowerInvariant();
    }
}
