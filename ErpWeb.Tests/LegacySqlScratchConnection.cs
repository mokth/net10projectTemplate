using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace ErpWeb.Tests;

/// <summary>Connection selection for the older, database-writing concurrency tests.</summary>
internal static class LegacySqlScratchConnection
{
    internal const string EnvironmentVariable = "ERPWEB_MULTI_WAC_SQL_TEST_CONNECTION";

    internal static string? Get()
    {
        var connectionString = Environment.GetEnvironmentVariable(EnvironmentVariable);
        if (string.IsNullOrWhiteSpace(connectionString)) return null;

        try
        {
            var connection = new SqlConnectionStringBuilder(connectionString);
            if (!string.Equals(connection.DataSource, @".\SQLEXPRESS", StringComparison.OrdinalIgnoreCase)
                || !connection.IntegratedSecurity
                || !string.IsNullOrEmpty(connection.AttachDBFilename)
                || !string.IsNullOrEmpty(connection.FailoverPartner)
                || connection.UserInstance
                || !Regex.IsMatch(connection.InitialCatalog, @"\ACodex_ReplayNeutral_Test_[0-9a-f]{12}\z",
                    RegexOptions.CultureInvariant))
                return null;
            return connectionString;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}

/// <summary>Shows an explicit skip when the dedicated scratch connection is absent or unsafe.</summary>
public sealed class LegacySqlScratchFactAttribute : FactAttribute
{
    public LegacySqlScratchFactAttribute()
    {
        if (LegacySqlScratchConnection.Get() is null)
            Skip = "Requires the approved disposable SQL Server scratch runner on .\\SQLEXPRESS.";
    }
}
