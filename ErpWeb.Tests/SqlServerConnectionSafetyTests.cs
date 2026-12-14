using System.Reflection;
using ErpWeb.Tests.Admin.Transaction;
using ErpWeb.Tests.Inventory.Transaction;
using ErpWeb.Tests.Procurement.Master;
using ErpWeb.Tests.Procurement.Transaction;
using ErpWeb.Tests.Sales.Master;
using ErpWeb.Tests.Sales.Transaction;

namespace ErpWeb.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SqlServerConnectionSafetyCollection
{
    public const string Name = "SQL Server connection safety";
}

[Collection(SqlServerConnectionSafetyCollection.Name)]
public sealed class SqlServerConnectionSafetyTests
{
    private static readonly Type[] LegacySuites =
    [
        typeof(AdSmNumAdminSqlServerConcurrencyTests),
        typeof(IvInventoryPostingSqlServerConcurrencyTests),
        typeof(PoPrSqlServerConcurrencyTests),
        typeof(PoOrderSqlServerConcurrencyTests),
        typeof(PoInvoiceSqlServerConcurrencyTests),
        typeof(PoMasterRefSqlServerConcurrencyTests),
        typeof(PoSupplierSqlServerConcurrencyTests),
        typeof(SaCustSqlServerConcurrencyTests),
        typeof(SaQtSqlServerConcurrencyTests),
        typeof(SaSoLineReserveSqlServerConcurrencyTests),
        typeof(SaSoRevisionSqlServerConcurrencyTests),
        typeof(SaInvoiceSqlServerConcurrencyTests),
        typeof(SaCdnSqlServerConcurrencyTests)
    ];

    [Fact]
    public void Legacy_sql_suites_never_select_the_application_default_connection()
    {
        WithConnections(null, () =>
        {
            Assert.All(ReadSelections(), selection => Assert.Null(selection));
            Assert.NotNull(new LegacySqlScratchFactAttribute().Skip);
        });
    }

    [Theory]
    [InlineData(@"Server=.\SQLEXPRESS;Database=ERPWeb;Trusted_Connection=True")]
    [InlineData(@"Server=remote\SQLEXPRESS;Database=Codex_ReplayNeutral_Test_012345abcdef;Trusted_Connection=True")]
    [InlineData(@"Server=.\SQLEXPRESS;Database=Codex_ReplayNeutral_Test_012345abcdef;User ID=demo;Password=demo")]
    [InlineData(@"Server=.\SQLEXPRESS;Database=Codex_ReplayNeutral_Test_012345abcdeZ;Trusted_Connection=True")]
    [InlineData(@"Server=.\SQLEXPRESS;Database=Codex_ReplayNeutral_Test_012345abcdef;Trusted_Connection=True;Failover Partner=remote")]
    [InlineData(@"Server=.\SQLEXPRESS;Database=Codex_ReplayNeutral_Test_012345abcdef;Trusted_Connection=True;AttachDbFilename=C:\unsafe.mdf")]
    [InlineData("not a connection string")]
    public void Legacy_sql_suites_reject_non_scratch_connections(string scratch)
    {
        WithConnections(scratch, () =>
        {
            Assert.All(ReadSelections(), selection => Assert.Null(selection));
            Assert.NotNull(new LegacySqlScratchFactAttribute().Skip);
        });
    }

    [Fact]
    public void Legacy_sql_suites_accept_the_approved_runner_connection_without_opening_it()
    {
        const string scratch = @"Server=.\SQLEXPRESS;Database=Codex_ReplayNeutral_Test_012345abcdef;Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=true";
        WithConnections(scratch, () =>
        {
            Assert.All(ReadSelections(), selection => Assert.Equal(scratch, selection));
            Assert.Null(new LegacySqlScratchFactAttribute().Skip);
        });
    }

    private static string?[] ReadSelections() => LegacySuites.Select(type =>
    {
        var method = type.GetMethod("GetSqlServerConnectionString", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        return (string?)method.Invoke(null, null);
    }).ToArray();

    private static void WithConnections(string? scratch, Action assertion)
    {
        const string defaultKey = "ConnectionStrings__DefaultConnection";
        const string scratchKey = "ERPWEB_MULTI_WAC_SQL_TEST_CONNECTION";
        var oldDefault = Environment.GetEnvironmentVariable(defaultKey);
        var oldScratch = Environment.GetEnvironmentVariable(scratchKey);
        try
        {
            // This is an unreachable synthetic connection; the test never opens it.
            Environment.SetEnvironmentVariable(defaultKey,
                "Server=127.0.0.1,1;Database=ERPWeb;Connect Timeout=1;TrustServerCertificate=True");
            Environment.SetEnvironmentVariable(scratchKey, scratch);
            assertion();
        }
        finally
        {
            Environment.SetEnvironmentVariable(defaultKey, oldDefault);
            Environment.SetEnvironmentVariable(scratchKey, oldScratch);
        }
    }
}
