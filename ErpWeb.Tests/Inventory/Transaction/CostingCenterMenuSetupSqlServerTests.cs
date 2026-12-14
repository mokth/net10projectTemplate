using System.Text.RegularExpressions;
using ErpWeb.Model.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Tests.Inventory.Transaction;

[Trait(TestCategories.Name, TestCategories.Inventory)]
[Trait(TestCategories.Name, TestCategories.SqlServer)]
public sealed class CostingCenterMenuSetupSqlServerTests
{
    [MultiWacReceiptSqlFact]
    public async Task SqlServer_costing_menu_setup_requires_permissions_and_is_atomic()
    {
        var connectionString = Environment.GetEnvironmentVariable(IvMultiWacReceiptSqlServerTests.ConnectionEnvironment)!;
        var target = new SqlConnectionStringBuilder(connectionString);
        Assert.True(string.Equals(target.DataSource, @".\SQLEXPRESS", StringComparison.OrdinalIgnoreCase));
        Assert.Matches(@"\ACodex_ReplayNeutral_Test_[0-9a-f]{12}\z", target.InitialCatalog);

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        Assert.Equal(target.InitialCatalog, await ScalarAsync<string>(connection, "SELECT DB_NAME()"));

        var missingSchema = await Assert.ThrowsAsync<SqlException>(() => ExecuteSetupAsync(connection));
        Assert.Contains("Menu", missingSchema.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, await ScalarAsync<int>(connection, "SELECT @@TRANCOUNT"));

        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(connectionString).Options;
        await using (var db = new AppDbContext(options))
            await db.Database.EnsureCreatedAsync();

        await ExecuteAsync(connection, """
            INSERT dbo.Menu (MenuCode, MenuName, SortOrder, AlwaysVisible, IsActive)
            VALUES (N'INVENTORY', N'Inventory', 1, 0, 1);
            INSERT dbo.Permission (PermissionCode, PermissionName, PermissionType, SortOrder, IsActive)
            VALUES (N'ACCESS', N'Access', N'Navigation', 1, 1),
                   (N'VIEW_COST', N'View Cost', N'Data', 19, 1);
            """);

        // A missing or disabled prerequisite must not leave a partially configured menu.
        var missing = await Assert.ThrowsAsync<SqlException>(() => ExecuteSetupAsync(connection));
        Assert.Contains("APPROVE", missing.Message, StringComparison.OrdinalIgnoreCase);
        await AssertNoSetupAsync(connection);

        await ExecuteAsync(connection, """
            INSERT dbo.Permission (PermissionCode, PermissionName, PermissionType, SortOrder, IsActive)
            VALUES (N'APPROVE', N'Approve', N'Action', 8, 0);
            """);
        var inactive = await Assert.ThrowsAsync<SqlException>(() => ExecuteSetupAsync(connection));
        Assert.Contains("APPROVE", inactive.Message, StringComparison.OrdinalIgnoreCase);
        await AssertNoSetupAsync(connection);

        await ExecuteAsync(connection, """
            UPDATE dbo.Permission SET IsActive = 1 WHERE PermissionCode = N'APPROVE';
            INSERT dbo.Permission (PermissionCode, PermissionName, PermissionType, SortOrder, IsActive)
            VALUES (N'REPAIR_COST', N'Repair Cost', N'Action', 40, 0);
            """);
        var inactiveRepair = await Assert.ThrowsAsync<SqlException>(() => ExecuteSetupAsync(connection));
        Assert.Contains("REPAIR_COST", inactiveRepair.Message, StringComparison.OrdinalIgnoreCase);
        await ExecuteAsync(connection, "DELETE FROM dbo.Permission WHERE PermissionCode = N'REPAIR_COST'");
        await AssertNoSetupAsync(connection);

        await ExecuteAsync(connection, "UPDATE dbo.Menu SET IsActive = 0 WHERE MenuCode = N'INVENTORY'");
        var inactiveParent = await Assert.ThrowsAsync<SqlException>(() => ExecuteSetupAsync(connection));
        Assert.Contains("INVENTORY", inactiveParent.Message, StringComparison.OrdinalIgnoreCase);
        await AssertNoSetupAsync(connection);
        await ExecuteAsync(connection, "UPDATE dbo.Menu SET IsActive = 1 WHERE MenuCode = N'INVENTORY'");

        // An error after inserting the menu and repair permission must roll everything back.
        await ExecuteAsync(connection, """
            CREATE TRIGGER dbo.TR_CostingMenuTestFailure ON dbo.MenuPermission AFTER INSERT AS
            BEGIN
                THROW 51999, 'Injected menu setup failure.', 1;
            END
            """);
        var injected = await Assert.ThrowsAsync<SqlException>(() => ExecuteSetupAsync(connection));
        Assert.Contains("Injected menu setup failure", injected.Message, StringComparison.Ordinal);
        await AssertNoSetupAsync(connection);
        await ExecuteAsync(connection, "DROP TRIGGER dbo.TR_CostingMenuTestFailure");

        await ExecuteSetupAsync(connection);
        await ExecuteAsync(connection, """
            UPDATE mp SET IsActive = 0 FROM dbo.MenuPermission mp
            JOIN dbo.Menu m ON m.MenuId = mp.MenuId
            JOIN dbo.Permission p ON p.PermissionId = mp.PermissionId
            WHERE m.MenuCode = N'INV_COSTING_CENTER' AND p.PermissionCode = N'APPROVE';
            """);
        await ExecuteSetupAsync(connection);

        Assert.Equal(4, await ScalarAsync<int>(connection, """
            SELECT COUNT(*) FROM dbo.Menu m
            JOIN dbo.MenuPermission mp ON mp.MenuId = m.MenuId
            JOIN dbo.Permission p ON p.PermissionId = mp.PermissionId
            WHERE m.MenuCode = N'INV_COSTING_CENTER' AND m.IsActive = 1
              AND mp.IsActive = 1 AND p.IsActive = 1
              AND p.PermissionCode IN (N'ACCESS', N'VIEW_COST', N'REPAIR_COST', N'APPROVE');
            """));
        Assert.Equal(1, await ScalarAsync<int>(connection, """
            SELECT COUNT(*) FROM dbo.Menu m JOIN dbo.Menu parent ON parent.MenuId = m.ParentMenuId
            WHERE m.MenuCode = N'INV_COSTING_CENTER' AND parent.MenuCode = N'INV_INQUIRY'
              AND m.Route = N'/inventory/costing-center' AND m.SortOrder = 12;
            """));
        Assert.Equal(0, await ScalarAsync<int>(connection, "SELECT COUNT(*) FROM dbo.RoleMenuPermission"));

        await ExecuteAsync(connection, "UPDATE dbo.Menu SET IsActive = 0 WHERE MenuCode = N'INV_INQUIRY'");
        var inactiveInquiry = await Assert.ThrowsAsync<SqlException>(() => ExecuteSetupAsync(connection));
        Assert.Contains("INV_INQUIRY", inactiveInquiry.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, await ScalarAsync<int>(connection, "SELECT @@TRANCOUNT"));
    }

    private static async Task AssertNoSetupAsync(SqlConnection connection)
    {
        Assert.Equal(0, await ScalarAsync<int>(connection, "SELECT COUNT(*) FROM dbo.Permission WHERE PermissionCode = N'REPAIR_COST'"));
        Assert.Equal(0, await ScalarAsync<int>(connection, "SELECT COUNT(*) FROM dbo.Menu WHERE MenuCode IN (N'INV_INQUIRY', N'INV_COSTING_CENTER')"));
        Assert.Equal(0, await ScalarAsync<int>(connection, "SELECT COUNT(*) FROM dbo.MenuPermission"));
        Assert.Equal(0, await ScalarAsync<int>(connection, "SELECT COUNT(*) FROM dbo.RoleMenuPermission"));
    }

    private static async Task ExecuteSetupAsync(SqlConnection connection)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "scripts", "init-inv-costing-center-menu.sql")))
            directory = directory.Parent;
        if (directory is null) throw new FileNotFoundException("Costing Center menu setup script not found.");
        var script = await File.ReadAllTextAsync(Path.Combine(directory.FullName, "scripts", "init-inv-costing-center-menu.sql"));
        foreach (var batch in Regex.Split(script, @"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            if (!string.IsNullOrWhiteSpace(batch)) await ExecuteAsync(connection, batch);
    }

    private static async Task ExecuteAsync(SqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(SqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (T)(await command.ExecuteScalarAsync())!;
    }
}
