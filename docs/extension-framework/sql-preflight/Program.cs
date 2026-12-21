using Microsoft.Data.SqlClient;

// Read-only auxiliary preflight; never writes the supplied application database.
var explicitConnection = Environment.GetEnvironmentVariable("GATE0_SQL_CONNECTION_STRING");
var supplied = explicitConnection ?? @"Server=.\SQLEXPRESS;Database=ERPWeb;Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=true";
var login = Environment.GetEnvironmentVariable("GATE0_SQL_USER");
var password = Environment.GetEnvironmentVariable("GATE0_SQL_PASSWORD");
var servers = !string.IsNullOrWhiteSpace(explicitConnection) ? new[] { new SqlConnectionStringBuilder(supplied).DataSource }
    : string.IsNullOrEmpty(login) ? new[] { @".\SQLEXPRESS" }
    : new[] { @".\SQLEXPRESS", "tcp:127.0.0.1,1433", "tcp:192.168.1.5,1433" };
foreach (var server in servers)
{
    var settings = new SqlConnectionStringBuilder(supplied) { DataSource = server };
    if (string.IsNullOrWhiteSpace(explicitConnection) && !string.IsNullOrEmpty(login))
    {
        settings.IntegratedSecurity = false;
        settings.UserID = login;
        settings.Password = password ?? throw new InvalidOperationException("SQL password environment input missing.");
        settings.ConnectTimeout = 5;
    }
    await using var connection = new SqlConnection(settings.ConnectionString);
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    try
    {
        await connection.OpenAsync(timeout.Token);
        await using var command = connection.CreateCommand();
        command.CommandText = "SET NOCOUNT ON; SELECT DB_NAME(), CONVERT(nvarchar(128),SERVERPROPERTY('ServerName')), HAS_PERMS_BY_NAME(NULL,NULL,'CREATE ANY DATABASE');";
        command.CommandTimeout = 5;
        await using var reader = await command.ExecuteReaderAsync(timeout.Token);
        while (await reader.ReadAsync(timeout.Token))
            Console.WriteLine($"Database={reader.GetValue(0)} Server={reader.GetValue(1)} CanCreateScratchDatabase={reader.GetValue(2)}");
        Console.WriteLine($"PASS: {server} read-only SQL preflight. No schema/data writes.");
        return 0;
    }
    catch (SqlException ex)
    {
        Console.Error.WriteLine($"BLOCKED: {server}, SQL error {ex.Number}: {ex.Message}");
    }
    catch (OperationCanceledException)
    {
        Console.Error.WriteLine($"BLOCKED: {server}, connection cancelled after bounded timeout.");
    }
}
return 1;
