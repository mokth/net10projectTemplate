using System.Text.RegularExpressions;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Services;
using ErpWeb.Core.StockLedger;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Inventory;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using System.Data.Common;

namespace ErpWeb.Tests.Inventory.Transaction;

[Trait(TestCategories.Name, TestCategories.Inventory)]
[Trait(TestCategories.Name, TestCategories.SqlServer)]
public sealed class ItemCostInquirySqlServerTests
{
    [MultiWacReceiptSqlFact]
    public async Task SqlServer_item_cost_menu_setup_is_atomic()
    {
        var connectionString = Environment.GetEnvironmentVariable(IvMultiWacReceiptSqlServerTests.ConnectionEnvironment)!;
        var target = new SqlConnectionStringBuilder(connectionString);
        Assert.True(string.Equals(target.DataSource, @".\SQLEXPRESS", StringComparison.OrdinalIgnoreCase));
        Assert.Matches(@"\ACodex_ReplayNeutral_Test_[0-9a-f]{12}\z", target.InitialCatalog);

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        Assert.Equal(target.InitialCatalog, await ScalarAsync<string>(connection, "SELECT DB_NAME()"));

        // Missing schema fails cleanly without leaving an open transaction.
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

        // Missing EXPORT prerequisite fails atomically.
        var missingExport = await Assert.ThrowsAsync<SqlException>(() => ExecuteSetupAsync(connection));
        Assert.Contains("EXPORT", missingExport.Message, StringComparison.OrdinalIgnoreCase);
        await AssertNoSetupAsync(connection);

        await ExecuteAsync(connection, """
            INSERT dbo.Permission (PermissionCode, PermissionName, PermissionType, SortOrder, IsActive)
            VALUES (N'EXPORT', N'Export', N'Action', 15, 0);
            """);
        var inactiveExport = await Assert.ThrowsAsync<SqlException>(() => ExecuteSetupAsync(connection));
        Assert.Contains("EXPORT", inactiveExport.Message, StringComparison.OrdinalIgnoreCase);
        await AssertNoSetupAsync(connection);

        await ExecuteAsync(connection, "UPDATE dbo.Permission SET IsActive = 1 WHERE PermissionCode = N'EXPORT'");

        // Conflicting route on another active menu fails atomically.
        await ExecuteAsync(connection, """
            INSERT dbo.Menu (MenuCode, MenuName, Route, SortOrder, AlwaysVisible, IsActive)
            VALUES (N'OTHER_CONFLICT', N'Conflict', N'/inventory/item-cost-inquiry', 99, 0, 1);
            """);
        var conflict = await Assert.ThrowsAsync<SqlException>(() => ExecuteSetupAsync(connection));
        Assert.Contains("already assigned", conflict.Message, StringComparison.OrdinalIgnoreCase);
        await ExecuteAsync(connection, "DELETE FROM dbo.Menu WHERE MenuCode = N'OTHER_CONFLICT'");
        await AssertNoSetupAsync(connection);

        // Injected failure rolls back everything atomically.
        await ExecuteAsync(connection, """
            CREATE TRIGGER dbo.TR_ItemCostMenuTestFailure ON dbo.MenuPermission AFTER INSERT AS
            BEGIN
                THROW 51999, 'Injected item cost menu failure.', 1;
            END
            """);
        var injected = await Assert.ThrowsAsync<SqlException>(() => ExecuteSetupAsync(connection));
        Assert.Contains("Injected item cost menu failure", injected.Message, StringComparison.Ordinal);
        await AssertNoSetupAsync(connection);
        await ExecuteAsync(connection, "DROP TRIGGER dbo.TR_ItemCostMenuTestFailure");

        // Idempotent setup twice (reactivating a deactivated mapping).
        await ExecuteSetupAsync(connection);
        await ExecuteAsync(connection, """
            UPDATE mp SET IsActive = 0 FROM dbo.MenuPermission mp
            JOIN dbo.Menu m ON m.MenuId = mp.MenuId
            JOIN dbo.Permission p ON p.PermissionId = mp.PermissionId
            WHERE m.MenuCode = N'INV_ITEM_COST_INQ' AND p.PermissionCode = N'EXPORT';
            """);
        await ExecuteSetupAsync(connection);

        Assert.Equal(3, await ScalarAsync<int>(connection, """
            SELECT COUNT(*) FROM dbo.Menu m
            JOIN dbo.MenuPermission mp ON mp.MenuId = m.MenuId
            JOIN dbo.Permission p ON p.PermissionId = mp.PermissionId
            WHERE m.MenuCode = N'INV_ITEM_COST_INQ' AND m.IsActive = 1
              AND mp.IsActive = 1 AND p.IsActive = 1
              AND p.PermissionCode IN (N'ACCESS', N'VIEW_COST', N'EXPORT');
            """));
        Assert.Equal(1, await ScalarAsync<int>(connection, """
            SELECT COUNT(*) FROM dbo.Menu m JOIN dbo.Menu parent ON parent.MenuId = m.ParentMenuId
            WHERE m.MenuCode = N'INV_ITEM_COST_INQ' AND parent.MenuCode = N'INV_INQUIRY'
              AND m.Route = N'/inventory/item-cost-inquiry' AND m.SortOrder = 13;
            """));
        Assert.Equal(0, await ScalarAsync<int>(connection, "SELECT COUNT(*) FROM dbo.RoleMenuPermission"));

        // Unexpected extra active mapping is detected without deleting grants.
        await ExecuteAsync(connection, """
            INSERT dbo.Permission (PermissionCode, PermissionName, PermissionType, SortOrder, IsActive)
            VALUES (N'DELETE', N'Delete', N'Action', 4, 1);
            INSERT dbo.MenuPermission (MenuId, PermissionId, SortOrder, IsActive)
            SELECT m.MenuId, p.PermissionId, p.SortOrder, 1
            FROM dbo.Menu m CROSS JOIN dbo.Permission p
            WHERE m.MenuCode = N'INV_ITEM_COST_INQ' AND p.PermissionCode = N'DELETE';
            """);
        var unexpected = await Assert.ThrowsAsync<SqlException>(() => ExecuteSetupAsync(connection));
        Assert.Contains("unexpected active permission mappings", unexpected.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, await ScalarAsync<int>(connection, "SELECT @@TRANCOUNT"));
    }

    [MultiWacReceiptSqlFact]
    public async Task SqlServer_item_cost_read_is_consistent()
    {
        var connectionString = Environment.GetEnvironmentVariable(IvMultiWacReceiptSqlServerTests.ConnectionEnvironment)!;
        var target = new SqlConnectionStringBuilder(connectionString);
        Assert.True(string.Equals(target.DataSource, @".\SQLEXPRESS", StringComparison.OrdinalIgnoreCase));
        Assert.Matches(@"\ACodex_ReplayNeutral_Test_[0-9a-f]{12}\z", target.InitialCatalog);

        var writeDetector = new WriteGuardInterceptor();
        var writeOptions = new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(connectionString).Options;
        var readOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer(connectionString)
            .AddInterceptors(writeDetector)
            .Options;

        IDbContextFactory<AppDbContext> writeFactory = new TestDbContextFactory(writeOptions);
        IDbContextFactory<AppDbContext> readFactory = new TestDbContextFactory(readOptions);

        await using (var db = await writeFactory.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            db.IvWarehouses.Add(new IvWarehouse { CompanyCode = "DEMO", BranchCode = "HQ", WarehouseCode = "MAIN", IsActive = true });
            db.IvLocations.Add(new IvLocation { CompanyCode = "DEMO", BranchCode = "HQ", WarehouseCode = "MAIN", LocCode = "BIN1", IsActive = true });
            db.MsUoms.Add(new MsUom { CompanyCode = "DEMO", UomCode = "EA", IsActive = true });
            db.IvClasses.Add(new IvClass { CompanyCode = "DEMO", IClassCode = "RAW", IsActive = true });
            db.IvStatuses.Add(new IvStatus { CompanyCode = "DEMO", IStatus = "ACTIVE", IsActive = true });
            db.IvStockMasters.Add(new IvStockMaster
            {
                CompanyCode = "DEMO",
                ICode = "WAC-SQL",
                IDesc = "SQL Consistency Item",
                IClassCode = "RAW",
                StdUom = "EA",
                StockControl = true,
                LotControl = false,
                IsActive = true,
                PurchasePrice = 10m
            });
            await db.SaveChangesAsync();
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
        }

        var today = new DateTime(2026, 10, 15);
        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(writeFactory, today, enableBackdatedReplay: true);
        var mi = InventoryLedgerTestFixture.CreateMiscIssue(writeFactory, today, enableBackdatedReplay: true);

        await PostMrAsync(mr, "WAC-SQL", new DateTime(2026, 9, 5, 9, 0, 0), 10m, 10m);
        await PostMiAsync(writeFactory, mi, "WAC-SQL", new DateTime(2026, 9, 15, 9, 0, 0), 6m);

        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        access.Setup(x => x.RefreshPermissionsAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        var report = new StockValuationReportService(readFactory, new InventoryAsOfStockService());
        var inquiry = new ItemCostInquiryService(
            readFactory,
            InventoryTenantTestHelper.CreateTenantContext(),
            access.Object,
            new FixedCurrentDateService(today),
            report,
            new StockCostMethodResolver(),
            new ItemStandardCostResolver(),
            NullLogger<ItemCostInquiryService>.Instance);

        writeDetector.EnforceReadOnly = true;
        var initial = await inquiry.GetPageAsync(new ItemCostInquiryQuery("WAC-SQL", new DateTime(2026, 9, 1), new DateTime(2026, 9, 30)));
        Assert.True(initial.Succeeded, initial.Message);
        Assert.Equal(4m, initial.Data!.Summary.ClosingQty);
        Assert.Equal(40m, initial.Data.Summary.ClosingValue);
        Assert.Empty(writeDetector.ObservedWrites);

        // Concurrent/interleaved backdated receipt changes stock; stale stamp must be refused.
        writeDetector.EnforceReadOnly = false;
        await PostMrAsync(mr, "WAC-SQL", new DateTime(2026, 9, 3, 9, 0, 0), 10m, 20m);

        writeDetector.EnforceReadOnly = true;
        var stale = await inquiry.GetPageAsync(new ItemCostInquiryQuery(
            "WAC-SQL",
            new DateTime(2026, 9, 1),
            new DateTime(2026, 9, 30),
            ExpectedDataStamp: initial.Data.DataStamp));
        Assert.False(stale.Succeeded);
        Assert.Equal(ItemCostInquiryStatuses.StaleData, stale.StatusCode);

        // Fresh read observes consistent post-replay WAC state (14 EA, RM210, RM15 avg) with zero writes.
        var refreshed = await inquiry.GetPageAsync(new ItemCostInquiryQuery("WAC-SQL", new DateTime(2026, 9, 1), new DateTime(2026, 9, 30)));
        Assert.True(refreshed.Succeeded, refreshed.Message);
        Assert.Equal(14m, refreshed.Data!.Summary.ClosingQty);
        Assert.Equal(210m, refreshed.Data.Summary.ClosingValue);
        Assert.Equal(15m, refreshed.Data.Summary.CarryingUnitCost);
        Assert.Empty(writeDetector.ObservedWrites);
    }

    private static async Task PostMrAsync(IvMiscReceiptService svc, string item, DateTime dt, decimal qty, decimal unitCost)
    {
        var save = await svc.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = dt,
            Lines =
            [
                new IvMiscReceiptLineRequest
                {
                    ICode = item, ToWarehouse = "MAIN", ToLocation = "BIN1",
                    Quantity = qty, Uom = "EA", UnitPrice = unitCost, PriceConfirmed = true,
                    IClassCode = "RAW", IStatus = "ACTIVE", Reason = "SQL_TEST"
                }
            ]
        });
        Assert.True(save.Succeeded, save.ErrorMessage);
        var posted = await svc.PostAsync([save.BatchNo]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
    }

    private static async Task PostMiAsync(IDbContextFactory<AppDbContext> factory, IvMiscIssueService svc, string item, DateTime dt, decimal qty)
    {
        int balId;
        await using (var db = await factory.CreateDbContextAsync())
            balId = await db.IvBalLocs.Where(b => b.ICode == item && b.WhCode == "MAIN" && b.IStatus == "ACTIVE").Select(b => b.Id).SingleAsync();
        var save = await svc.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = dt,
            Lines =
            [
                new IvMiscIssueLineRequest
                {
                    FromBalLocId = balId, ICode = item, FrWarehouse = "MAIN", FrLocation = "BIN1",
                    Quantity = qty, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "SQL_TEST"
                }
            ]
        });
        Assert.True(save.Succeeded, save.ErrorMessage);
        var posted = await svc.PostAsync([save.BatchNo]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
    }

    private static async Task AssertNoSetupAsync(SqlConnection connection)
    {
        Assert.Equal(0, await ScalarAsync<int>(connection, "SELECT COUNT(*) FROM dbo.Menu WHERE MenuCode IN (N'INV_INQUIRY', N'INV_ITEM_COST_INQ')"));
        Assert.Equal(0, await ScalarAsync<int>(connection, "SELECT COUNT(*) FROM dbo.MenuPermission"));
        Assert.Equal(0, await ScalarAsync<int>(connection, "SELECT COUNT(*) FROM dbo.RoleMenuPermission"));
    }

    private static async Task ExecuteSetupAsync(SqlConnection connection)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "scripts", "init-inv-item-cost-inquiry-menu.sql")))
            directory = directory.Parent;
        if (directory is null) throw new FileNotFoundException("Item Cost Inquiry menu setup script not found.");
        var script = await File.ReadAllTextAsync(Path.Combine(directory.FullName, "scripts", "init-inv-item-cost-inquiry-menu.sql"));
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

    private sealed class WriteGuardInterceptor : DbCommandInterceptor
    {
        public bool EnforceReadOnly { get; set; }
        public List<string> ObservedWrites { get; } = [];

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            RecordIfWrite(command.CommandText);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            RecordIfWrite(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        private void RecordIfWrite(string sql)
        {
            if (!EnforceReadOnly) return;
            var trimmed = sql.TrimStart();
            if (trimmed.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("DELETE", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("MERGE", StringComparison.OrdinalIgnoreCase))
            {
                ObservedWrites.Add(trimmed);
            }
        }
    }
}
