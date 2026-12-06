using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Services;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Repositories.Inventory;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ErpWeb.Tests.Inventory.Transaction;
/// <summary>
/// Close / reopen workflow and the stored-snapshot generation (plan-inventoryPeriodClose Phase 2).
/// </summary>
[Trait(TestCategories.Name, TestCategories.Inventory)]
[Trait(TestCategories.Name, TestCategories.InventoryPeriodClose)]
public class IvPeriodCloseServiceTests : IAsyncLifetime
{
    private static readonly DateTime Today = new(2026, 9, 24);
    private static readonly DateTime JulyFrom = new(2026, 7, 1);
    private static readonly DateTime JulyTo = new(2026, 7, 31);
    private static readonly DateTime AugustFrom = new(2026, 8, 1);
    private static readonly DateTime AugustTo = new(2026, 8, 31);

    private readonly SqliteConnection _connection;
    private IDbContextFactory<AppDbContext> _factory;

    public IvPeriodCloseServiceTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .Options;
        _factory = new TestDbContextFactory(options);
        using var db = _factory.CreateDbContext();
        db.Database.EnsureCreated();
    }

    public async Task InitializeAsync()
    {
        await using var db = await _factory.CreateDbContextAsync();
        db.IvWarehouses.Add(new IvWarehouse { CompanyCode = "DEMO", BranchCode = "HQ", WarehouseCode = "MAIN", IsActive = true });
        db.IvLocations.Add(new IvLocation { CompanyCode = "DEMO", BranchCode = "HQ", WarehouseCode = "MAIN", LocCode = "BIN1", IsActive = true });
        db.MsUoms.Add(new MsUom { CompanyCode = "DEMO", UomCode = "EA", IsActive = true });
        db.IvClasses.Add(new IvClass { CompanyCode = "DEMO", IClassCode = "RAW", IsActive = true });
        db.IvStatuses.Add(new IvStatus { CompanyCode = "DEMO", IStatus = "ACTIVE", IsActive = true });
        db.IvStockMasters.Add(new IvStockMaster
        {
            CompanyCode = "DEMO",
            ICode = "A100",
            IDesc = "Stock item",
            IClassCode = "RAW",
            StdUom = "EA",
            StockControl = true,
            LotControl = false,
            IsActive = true,
            PurchasePrice = 5m
        });
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync() => await _connection.DisposeAsync();

    // ── First close establishes the baseline ─────────────────────────────────────────────────────

    [Fact]
    public async Task First_close_accepts_any_start_and_records_the_plug()
    {
        await SeedPileAsync("A100", 100m);

        var result = await CreateService().CloseAsync(new IvPeriodCloseRequest
        {
            PeriodFrom = JulyFrom,
            PeriodTo = JulyTo
        });

        Assert.True(result.Succeeded, result.ErrorMessage);

        await using var db = await _factory.CreateDbContextAsync();
        var header = await db.IvPeriodCloseHdrs.SingleAsync();
        Assert.Equal(IvPeriodCloseStatuses.Closed, header.Status);
        Assert.Equal(1, header.LineCount);
        Assert.Equal(1, header.OpeningAdjustSlices);
        Assert.Equal(0, header.CarryForwardMismatchSlices);
        Assert.Equal(0, header.SkippedZeroSlices);

        var line = await db.IvPeriodCloseBals.SingleAsync();
        Assert.Equal(0m, line.OpeningQty);
        Assert.Equal(100m, line.OpeningAdjustQty);
        Assert.Equal(0m, line.InQty);
        Assert.Equal(0m, line.OutQty);
        Assert.Equal(100m, line.ClosingQty);
        Assert.True(line.CarryForwardOk);
    }

    [Fact]
    public async Task First_close_invariant_closing_equals_opening_plus_plug_plus_in_minus_out()
    {
        // Pile 100 with a July MR of 100: ledger agrees, so no plug is needed.
        var balId = await SeedPileAsync("A100", 100m);
        await SeedHistoryAsync(balId, trxType: IvTrxTypes.MiscellaneousReceipt, date: new DateTime(2026, 7, 15), inQty: 100m);

        var result = await CreateService().CloseAsync(new IvPeriodCloseRequest
        {
            PeriodFrom = JulyFrom,
            PeriodTo = JulyTo
        });

        Assert.True(result.Succeeded, result.ErrorMessage);
        await using var db = await _factory.CreateDbContextAsync();
        var line = await db.IvPeriodCloseBals.SingleAsync();
        Assert.Equal(0m, line.OpeningQty);
        Assert.Equal(0m, line.OpeningAdjustQty);
        Assert.Equal(100m, line.InQty);
        Assert.Equal(0m, line.OutQty);
        Assert.Equal(100m, line.ClosingQty);
        // Invariant: ClosingQty = OpeningQty + OpeningAdjustQty + InQty − OutQty
        Assert.Equal(
            line.OpeningQty + line.OpeningAdjustQty + line.InQty - line.OutQty,
            line.ClosingQty);
    }

    // ── Sequential / contiguous rule (D6) ────────────────────────────────────────────────────────

    [Fact]
    public async Task Second_close_must_be_contiguous()
    {
        await SeedPileAsync("A100", 0m);
        var svc = CreateService();
        Assert.True((await svc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = JulyFrom, PeriodTo = JulyTo })).Succeeded);

        // Skipping August: closing a period that starts mid-August must be refused, naming the expected start.
        var result = await svc.CloseAsync(new IvPeriodCloseRequest
        {
            PeriodFrom = new DateTime(2026, 8, 15),
            PeriodTo = new DateTime(2026, 8, 31)
        });

        Assert.False(result.Succeeded);
        Assert.Contains("2026-08-01", result.ErrorMessage);
    }

    [Fact]
    public async Task Duplicate_period_refused()
    {
        await SeedPileAsync("A100", 0m);
        var svc = CreateService();
        Assert.True((await svc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = JulyFrom, PeriodTo = JulyTo })).Succeeded);

        var again = await svc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = JulyFrom, PeriodTo = JulyTo });
        Assert.False(again.Succeeded);
        Assert.Contains("already been closed", again.ErrorMessage);
    }

    [Fact]
    public async Task Future_period_refused()
    {
        await SeedPileAsync("A100", 0m);
        var result = await CreateService().CloseAsync(new IvPeriodCloseRequest
        {
            PeriodFrom = new DateTime(2026, 10, 1),
            PeriodTo = new DateTime(2026, 10, 31)
        });

        Assert.False(result.Succeeded);
        Assert.Contains("future", result.ErrorMessage);
    }

    [Fact]
    public async Task New_partial_month_close_does_not_close_an_open_month()
    {
        await SeedPileAsync("A100", 0m);
        var result = await CreateService().CloseAsync(new IvPeriodCloseRequest
        {
            PeriodFrom = new DateTime(2026, 9, 1),
            PeriodTo = new DateTime(2026, 9, 15)
        });

        Assert.False(result.Succeeded);
        Assert.Contains("last day", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Empty(await db.IvPeriodCloseHdrs.ToArrayAsync());
        Assert.Empty(await db.IvPeriodCloseBals.ToArrayAsync());
    }

    [Theory]
    [InlineData(7, 15)]
    [InlineData(8, 31)]
    public async Task New_period_cannot_end_early_or_span_months(int endMonth, int endDay)
    {
        await SeedPileAsync("A100", 0m);
        var result = await CreateService().CloseAsync(new IvPeriodCloseRequest
        {
            PeriodFrom = JulyFrom,
            PeriodTo = new DateTime(2026, endMonth, endDay)
        });
        Assert.False(result.Succeeded);
        Assert.Contains("2026-07-31", result.ErrorMessage);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Empty(await db.IvPeriodCloseHdrs.ToArrayAsync());
    }

    [Fact]
    public async Task First_period_can_start_midmonth_and_close_at_month_end()
    {
        await SeedPileAsync("A100", 100m);
        var svc = CreateService();
        var july = await svc.CloseAsync(new IvPeriodCloseRequest
        {
            PeriodFrom = new DateTime(2026, 7, 15), PeriodTo = JulyTo
        });
        Assert.True(july.Succeeded, july.ErrorMessage);
        var august = await svc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = AugustFrom, PeriodTo = AugustTo });
        Assert.True(august.Succeeded, august.ErrorMessage);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(100m, (await db.IvPeriodCloseBals.SingleAsync(x => x.Header.PeriodFrom == AugustFrom)).OpeningQty);
    }

    [Fact]
    public async Task Existing_reopened_partial_period_keeps_original_dates()
    {
        await SeedPileAsync("A100", 0m);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IvPeriodCloseHdrs.Add(new IvPeriodCloseHdr
            {
                CompanyCode = "DEMO", BranchCode = "HQ", PeriodFrom = JulyFrom,
                PeriodTo = new DateTime(2026, 7, 15), Status = IvPeriodCloseStatuses.Reopened
            });
            await db.SaveChangesAsync();
        }
        var svc = CreateService();
        var original = await svc.CloseAsync(new IvPeriodCloseRequest
        {
            PeriodFrom = JulyFrom, PeriodTo = new DateTime(2026, 7, 15)
        });
        Assert.True(original.Succeeded, original.ErrorMessage);
        var remainder = await svc.CloseAsync(new IvPeriodCloseRequest
        {
            PeriodFrom = new DateTime(2026, 7, 16), PeriodTo = JulyTo
        });
        Assert.True(remainder.Succeeded, remainder.ErrorMessage);
    }

    // ── Carry-forward and D11 ─────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Reconciliation_uses_recorded_first_close_opening_balance()
    {
        var pileId = await SeedPileAsync("A100", 100m);
        var reconciliation = CreateReconciliation();
        var beforeClose = await reconciliation.ReconcileAsync();
        Assert.Contains(beforeClose.Findings, f => f.Code == "UNEXPECTED_BALANCE");
        var service = CreateService();
        var close = await service.CloseAsync(new IvPeriodCloseRequest
        {
            PeriodFrom = JulyFrom, PeriodTo = JulyTo
        });
        Assert.True(close.Succeeded, close.ErrorMessage);
        var result = await reconciliation.ReconcileAsync(iCode: "A100", whCode: "MAIN");
        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.DoesNotContain(result.Findings, f => f.Code is "MISMATCH" or "UNEXPECTED_BALANCE");

        await SeedIssueAsync(pileId, new DateTime(2026, 8, 10), 20m);
        await SetPileQuantityAsync(pileId, 80m);
        Assert.DoesNotContain((await reconciliation.ReconcileAsync()).Findings, f => f.Code == "MISMATCH");

        await SetPileQuantityAsync(pileId, 79m);
        var mismatch = Assert.Single((await reconciliation.ReconcileAsync()).Findings, f => f.Code == "MISMATCH");
        Assert.Equal((79m, -20m), (mismatch.BalLocQty, mismatch.HistoryNetQty));
        Assert.Contains("opening 100", mismatch.Message);
        await SetPileQuantityAsync(pileId, 80m);

        var august = await service.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = AugustFrom, PeriodTo = AugustTo });
        Assert.True(august.Succeeded, august.ErrorMessage);
        var reopened = await service.ReopenAsync(new IvPeriodCloseRequest
        {
            Id = august.Id, RowVersion = string.Empty, ReopenReason = "Verify reconciliation"
        });
        Assert.True(reopened.Succeeded, reopened.ErrorMessage);
        Assert.DoesNotContain((await reconciliation.ReconcileAsync()).Findings, f => f.Code == "MISMATCH");
        var reclosed = await service.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = AugustFrom, PeriodTo = AugustTo });
        Assert.True(reclosed.Succeeded, reclosed.ErrorMessage);
    }

    [Fact]
    public async Task Reconciliation_reports_unavailable_reopened_first_close_baseline()
    {
        await SeedPileAsync("A100", 100m);
        var service = CreateService();
        var close = await service.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = JulyFrom, PeriodTo = JulyTo });
        Assert.True(close.Succeeded, close.ErrorMessage);
        var reopened = await service.ReopenAsync(new IvPeriodCloseRequest
        {
            Id = close.Id, RowVersion = string.Empty, ReopenReason = "Verify baseline"
        });
        Assert.True(reopened.Succeeded, reopened.ErrorMessage);
        var reconciliation = CreateReconciliation();
        var result = await reconciliation.ReconcileAsync();
        Assert.Contains(result.Findings, f => f.Code == "OPENING_BASELINE_UNAVAILABLE");
        Assert.Contains(result.Findings, f => f.Code == "MISMATCH");
        var reclosed = await service.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = JulyFrom, PeriodTo = JulyTo });
        Assert.True(reclosed.Succeeded, reclosed.ErrorMessage);
        Assert.DoesNotContain((await reconciliation.ReconcileAsync()).Findings,
            f => f.Code is "OPENING_BASELINE_UNAVAILABLE" or "MISMATCH");
    }

    [Fact]
    public async Task Reconciliation_reports_incomplete_first_close_baseline()
    {
        await SeedPileAsync("A100", 100m);
        var close = await CreateService().CloseAsync(new IvPeriodCloseRequest { PeriodFrom = JulyFrom, PeriodTo = JulyTo });
        Assert.True(close.Succeeded, close.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.IvPeriodCloseHdrs.SingleAsync()).OpeningAdjustSlices++;
            await db.SaveChangesAsync();
        }
        var result = await CreateReconciliation().ReconcileAsync();
        Assert.Contains(result.Findings, f => f.Code == "OPENING_BASELINE_UNAVAILABLE");
        Assert.Contains(result.Findings, f => f.Code == "MISMATCH");
    }

    [Fact]
    public async Task Recorded_first_close_opening_balance_carries_forward_to_next_close()
    {
        await SeedPileAsync("A100", 100m);
        var svc = CreateService();
        var july = await svc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = JulyFrom, PeriodTo = JulyTo });
        Assert.True(july.Succeeded, july.ErrorMessage);

        var august = await svc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = AugustFrom, PeriodTo = AugustTo });
        Assert.True(august.Succeeded, august.ErrorMessage);

        await using var db = await _factory.CreateDbContextAsync();
        var line = await db.IvPeriodCloseBals.SingleAsync(x => x.Header.PeriodFrom == AugustFrom);
        Assert.Equal(100m, line.OpeningQty);
        Assert.Equal(0m, line.OpeningAdjustQty);
        Assert.Equal(100m, line.ClosingQty);
        Assert.True(line.CarryForwardOk);
    }

    [Fact]
    public async Task Recorded_opening_balance_survives_movements_reopen_and_reclose()
    {
        var balId = await SeedPileAsync("A100", 100m);
        var svc = CreateService();
        var july = await svc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = JulyFrom, PeriodTo = JulyTo });
        Assert.True(july.Succeeded, july.ErrorMessage);
        var reconciliation = CreateReconciliation();
        Assert.DoesNotContain((await reconciliation.ReconcileAsync()).Findings,
            f => f.Code is "MISMATCH" or "UNEXPECTED_BALANCE" or "OPENING_BASELINE_UNAVAILABLE");
        await SeedIssueAsync(balId, new DateTime(2026, 8, 10), 20m);
        await SetPileQuantityAsync(balId, 80m);
        Assert.DoesNotContain((await reconciliation.ReconcileAsync()).Findings, f => f.Code == "MISMATCH");

        var august = await svc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = AugustFrom, PeriodTo = AugustTo });
        Assert.True(august.Succeeded, august.ErrorMessage);
        var reopened = await svc.ReopenAsync(new IvPeriodCloseRequest
        {
            Id = august.Id, RowVersion = string.Empty, ReopenReason = "Correct August movement"
        });
        Assert.True(reopened.Succeeded, reopened.ErrorMessage);
        await SeedHistoryAsync(balId, IvTrxTypes.MiscellaneousReceipt, new DateTime(2026, 8, 20), 10m, batchNo: 2);
        await SetPileQuantityAsync(balId, 90m);

        var reclosed = await svc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = AugustFrom, PeriodTo = AugustTo });
        Assert.True(reclosed.Succeeded, reclosed.ErrorMessage);
        await using var db = await _factory.CreateDbContextAsync();
        var original = await db.IvPeriodCloseBals.SingleAsync(x => x.Header.PeriodFrom == JulyFrom);
        Assert.Equal(100m, original.OpeningAdjustQty);
        var line = await db.IvPeriodCloseBals.SingleAsync(x => x.Header.PeriodFrom == AugustFrom);
        Assert.Equal(100m, line.OpeningQty);
        Assert.Equal(0m, line.OpeningAdjustQty);
        Assert.Equal(10m, line.InQty);
        Assert.Equal(20m, line.OutQty);
        Assert.Equal(90m, line.ClosingQty);
    }

    [Fact]
    public async Task Recorded_opening_balance_uses_first_close_across_three_periods()
    {
        var balId = await SeedPileAsync("A100", 100m);
        var svc = CreateService();
        var june = await svc.CloseAsync(new IvPeriodCloseRequest
        {
            PeriodFrom = new DateTime(2026, 6, 1), PeriodTo = new DateTime(2026, 6, 30)
        });
        Assert.True(june.Succeeded, june.ErrorMessage);
        await SeedIssueAsync(balId, new DateTime(2026, 7, 10), 20m);
        await SetPileQuantityAsync(balId, 80m);
        var july = await svc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = JulyFrom, PeriodTo = JulyTo });
        Assert.True(july.Succeeded, july.ErrorMessage);
        await SeedHistoryAsync(balId, IvTrxTypes.MiscellaneousReceipt, new DateTime(2026, 8, 10), 5m, batchNo: 2);
        await SetPileQuantityAsync(balId, 85m);

        var august = await svc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = AugustFrom, PeriodTo = AugustTo });
        Assert.True(august.Succeeded, august.ErrorMessage);
        await using var db = await _factory.CreateDbContextAsync();
        var line = await db.IvPeriodCloseBals.SingleAsync(x => x.Header.PeriodFrom == AugustFrom);
        Assert.Equal(80m, line.OpeningQty);
        Assert.Equal(5m, line.InQty);
        Assert.Equal(85m, line.ClosingQty);
    }

    [Fact]
    public async Task Recorded_opening_balance_does_not_hide_changed_closed_history()
    {
        var balId = await SeedPileAsync("A100", 100m);
        var svc = CreateService();
        var july = await svc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = JulyFrom, PeriodTo = JulyTo });
        Assert.True(july.Succeeded, july.ErrorMessage);
        await SeedHistoryAsync(balId, IvTrxTypes.MiscellaneousReceipt, new DateTime(2026, 7, 20), 5m);
        await SetPileQuantityAsync(balId, 105m);

        var august = await svc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = AugustFrom, PeriodTo = AugustTo });
        Assert.False(august.Succeeded);
        Assert.Contains("carry-forward", august.ErrorMessage);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(1, await db.IvPeriodCloseHdrs.CountAsync());
        Assert.Equal(100m, (await db.IvPeriodCloseBals.SingleAsync()).ClosingQty);
    }

    [Fact]
    public async Task Recorded_opening_balance_does_not_hide_changed_current_balance()
    {
        var balId = await SeedPileAsync("A100", 100m);
        var svc = CreateService();
        var july = await svc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = JulyFrom, PeriodTo = JulyTo });
        Assert.True(july.Succeeded, july.ErrorMessage);
        await SetPileQuantityAsync(balId, 95m);

        var august = await svc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = AugustFrom, PeriodTo = AugustTo });
        Assert.False(august.Succeeded);
        Assert.Contains("MISMATCH", august.ErrorMessage);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(1, await db.IvPeriodCloseHdrs.CountAsync());
    }

    [Fact]
    public async Task Missing_first_close_opening_evidence_refuses_later_close_atomically()
    {
        await SeedPileAsync("A100", 100m);
        var svc = CreateService();
        var july = await svc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = JulyFrom, PeriodTo = JulyTo });
        Assert.True(july.Succeeded, july.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            // A first-period baseline can be absent because zero-closing slices are not persisted.
            var header = await db.IvPeriodCloseHdrs.SingleAsync();
            header.OpeningAdjustSlices++;
            await db.SaveChangesAsync();
        }

        var august = await svc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = AugustFrom, PeriodTo = AugustTo });
        Assert.False(august.Succeeded);
        Assert.Contains("opening balance evidence is incomplete", august.ErrorMessage);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(1, await verify.IvPeriodCloseHdrs.CountAsync());
        Assert.Equal(100m, (await verify.IvPeriodCloseBals.SingleAsync()).ClosingQty);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_opening_balance_close_is_serialized_and_save_failure_is_atomic()
    {
        var connectionString = Environment.GetEnvironmentVariable(IvMultiWacReceiptSqlServerTests.ConnectionEnvironment)
            ?? throw new InvalidOperationException("An isolated SQL Server connection is required.");
        var info = new SqlConnectionStringBuilder(connectionString);
        if (!string.Equals(info.DataSource, @".\SQLEXPRESS", StringComparison.OrdinalIgnoreCase)
            || !System.Text.RegularExpressions.Regex.IsMatch(info.InitialCatalog,
                @"\ACodex_ReplayNeutral_Test_[0-9a-f]{12}\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant))
            throw new InvalidOperationException("The SQL test requires a dedicated SQLEXPRESS scratch database.");
        await using (var connection = new SqlConnection(connectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT CASE WHEN DB_NAME() = @name THEN COUNT(*) ELSE -1 END FROM sys.tables";
            command.Parameters.AddWithValue("@name", info.InitialCatalog);
            if (Convert.ToInt32(await command.ExecuteScalarAsync()) != 0)
                throw new InvalidOperationException("The identity-checked scratch database must be empty.");
        }

        var failure = new FailAfterCloseSaveInterceptor();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer(connectionString).AddInterceptors(failure).Options;
        _factory = new TestDbContextFactory(options);
        await using (var db = await _factory.CreateDbContextAsync())
            await db.Database.EnsureCreatedAsync();
        await InitializeAsync();
        var balId = await SeedPileAsync("A100", 100m);
        var svc = CreateService();
        var july = await svc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = JulyFrom, PeriodTo = JulyTo });
        Assert.True(july.Succeeded, july.ErrorMessage);
        var reconciliation = CreateReconciliation();
        Assert.DoesNotContain((await reconciliation.ReconcileAsync()).Findings,
            f => f.Code is "MISMATCH" or "UNEXPECTED_BALANCE" or "OPENING_BASELINE_UNAVAILABLE");
        await SeedIssueAsync(balId, new DateTime(2026, 8, 10), 20m);
        await SetPileQuantityAsync(balId, 80m);
        Assert.DoesNotContain((await reconciliation.ReconcileAsync()).Findings, f => f.Code == "MISMATCH");
        await SetPileQuantityAsync(balId, 79m);
        Assert.Contains((await reconciliation.ReconcileAsync()).Findings, f => f.Code == "MISMATCH");
        await SetPileQuantityAsync(balId, 80m);

        IvPeriodCloseRequest AugustClose() => new() { PeriodFrom = AugustFrom, PeriodTo = AugustTo };
        failure.Arm();
        var error = await Assert.ThrowsAnyAsync<Exception>(() => svc.CloseAsync(AugustClose()));
        Assert.Contains("Injected close-save failure", error.ToString());
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(1, await db.IvPeriodCloseHdrs.CountAsync());
            Assert.Equal(1, await db.IvPeriodCloseBals.CountAsync());
        }

        var closes = await Task.WhenAll(svc.CloseAsync(AugustClose()), svc.CloseAsync(AugustClose()));
        Assert.Single(closes, x => x.Succeeded);
        Assert.Single(closes, x => !x.Succeeded);
        var header = Assert.Single((await svc.ListAsync()).ListPage!.Headers, x => x.PeriodFrom == AugustFrom);
        var reopen = await svc.ReopenAsync(new IvPeriodCloseRequest
        {
            Id = header.Id, RowVersion = header.RowVersion, ReopenReason = "Verify opening balance"
        });
        Assert.True(reopen.Succeeded, reopen.ErrorMessage);
        var reclose = await svc.CloseAsync(AugustClose());
        Assert.True(reclose.Succeeded, reclose.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var line = await db.IvPeriodCloseBals.SingleAsync(x => x.Header.PeriodFrom == AugustFrom);
            Assert.Equal(100m, line.OpeningQty);
            Assert.Equal(20m, line.OutQty);
            Assert.Equal(80m, line.ClosingQty);
            Assert.Equal(0m, line.OpeningAdjustQty);
        }
    }

    private sealed class FailAfterCloseSaveInterceptor : SaveChangesInterceptor
    {
        private int _armed;
        public void Arm() => Interlocked.Exchange(ref _armed, 1);
        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _armed, 0) == 1)
                throw new InvalidOperationException("Injected close-save failure");
            return ValueTask.FromResult(result);
        }
    }

    [Fact]
    public async Task Carry_forward_matches_across_two_closes()
    {
        var balId = await SeedPileAsync("A100", 100m);
        await SeedHistoryAsync(balId, trxType: IvTrxTypes.MiscellaneousReceipt, date: new DateTime(2026, 7, 15), inQty: 100m);

        var svc = CreateService();
        Assert.True((await svc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = JulyFrom, PeriodTo = JulyTo })).Succeeded);

        var august = await svc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = AugustFrom, PeriodTo = AugustTo });
        Assert.True(august.Succeeded, august.ErrorMessage);

        await using var db = await _factory.CreateDbContextAsync();
        var augustLine = await db.IvPeriodCloseBals
            .Where(x => x.Header.PeriodFrom == AugustFrom)
            .SingleAsync();
        Assert.Equal(100m, augustLine.OpeningQty);
        Assert.Equal(0m, augustLine.OpeningAdjustQty);
        Assert.Equal(100m, augustLine.ClosingQty);
        Assert.True(augustLine.CarryForwardOk);
    }

    [Fact]
    public async Task Carry_forward_mismatch_refuses()
    {
        var balId = await SeedPileAsync("A100", 100m);
        await SeedHistoryAsync(balId, trxType: IvTrxTypes.MiscellaneousReceipt, date: new DateTime(2026, 7, 15), inQty: 100m);

        var svc = CreateService();
        Assert.True((await svc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = JulyFrom, PeriodTo = JulyTo })).Succeeded);

        // Simulate a mutated July history: an extra +50 leg dated in July, pile bumped to match.
        await SeedHistoryAsync(balId, trxType: IvTrxTypes.MiscellaneousReceipt, date: new DateTime(2026, 7, 20), inQty: 50m, batchNo: 2, lineNo: 2);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var bal = await db.IvBalLocs.SingleAsync(x => x.Id == balId);
            bal.StdQty = 150m;
            await db.SaveChangesAsync();
        }

        var august = await svc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = AugustFrom, PeriodTo = AugustTo });
        Assert.False(august.Succeeded);
        Assert.Contains("carry-forward", august.ErrorMessage);
    }

    [Fact]
    public async Task D11_pile_ledger_divergence_refuses_on_a_later_close()
    {
        var balId = await SeedPileAsync("A100", 100m);
        await SeedHistoryAsync(balId, trxType: IvTrxTypes.MiscellaneousReceipt, date: new DateTime(2026, 7, 15), inQty: 100m);

        var svc = CreateService();
        Assert.True((await svc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = JulyFrom, PeriodTo = JulyTo })).Succeeded);

        // Pile now disagrees with the ledger (still says July 100) while the pile was edited to 95.
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var bal = await db.IvBalLocs.SingleAsync(x => x.Id == balId);
            bal.StdQty = 95m;
            await db.SaveChangesAsync();
        }

        // Reconciliation must report the MISMATCH (pile 95 vs ledger net 100) and block the close.
        var august = await svc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = AugustFrom, PeriodTo = AugustTo });
        Assert.False(august.Succeeded);
    }

    // ── D4 blocking batches and D9 findings ───────────────────────────────────────────────────────

    [Fact]
    public async Task New_batch_dated_inside_the_period_blocks_and_is_listed()
    {
        await SeedPileAsync("A100", 0m);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IvTrxBatches.Add(new IvTrxBatch
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                BatchNo = 77,
                TrxDtTime = new DateTime(2026, 7, 10),
                TrxType = IvTrxTypes.MiscellaneousReceipt,
                BatchStatus = IvBatchStatuses.New,
                RefNo = "G77"
            });
            await db.SaveChangesAsync();
        }

        var result = await CreateService().CloseAsync(new IvPeriodCloseRequest { PeriodFrom = JulyFrom, PeriodTo = JulyTo });
        Assert.False(result.Succeeded);
        Assert.Contains("77", result.ErrorMessage);
    }

    [Fact]
    public async Task Mismatch_blocks_the_close()
    {
        var balId = await SeedPileAsync("A100", 100m);
        await SeedHistoryAsync(balId, trxType: IvTrxTypes.MiscellaneousReceipt, date: new DateTime(2026, 7, 15), inQty: 90m);

        var result = await CreateService().CloseAsync(new IvPeriodCloseRequest { PeriodFrom = JulyFrom, PeriodTo = JulyTo });
        Assert.False(result.Succeeded);
        Assert.Contains("reconciliation finding", result.ErrorMessage);
    }

    [Fact]
    public async Task History_slice_mismatch_blocks_the_close()
    {
        var balId = await SeedPileAsync("A100", 100m);
        await SeedHistoryAsync(
            balId,
            trxType: IvTrxTypes.MiscellaneousReceipt,
            date: new DateTime(2026, 7, 15),
            inQty: 100m,
            toLoc: "BIN2");

        var result = await CreateService().CloseAsync(
            new IvPeriodCloseRequest { PeriodFrom = JulyFrom, PeriodTo = JulyTo });

        Assert.False(result.Succeeded);
        Assert.Contains("HISTORY_SLICE_MISMATCH", result.ErrorMessage);
    }

    // ── Reopen ─────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Reclose_refuses_later_period_until_earlier_reopened_period_is_closed()
    {
        await SeedPileAsync("A100", 0m);
        var svc = CreateService();
        var july = await svc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = JulyFrom, PeriodTo = JulyTo });
        Assert.True(july.Succeeded, july.ErrorMessage);
        var august = await svc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = AugustFrom, PeriodTo = AugustTo });
        Assert.True(august.Succeeded, august.ErrorMessage);
        Assert.True((await svc.ReopenAsync(new IvPeriodCloseRequest
        {
            Id = august.Id, RowVersion = string.Empty, ReopenReason = "Correct both months"
        })).Succeeded);
        Assert.True((await svc.ReopenAsync(new IvPeriodCloseRequest
        {
            Id = july.Id, RowVersion = string.Empty, ReopenReason = "Correct both months"
        })).Succeeded);

        var outOfOrder = await svc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = AugustFrom, PeriodTo = AugustTo });
        Assert.False(outOfOrder.Succeeded);
        Assert.Contains("earlier", outOfOrder.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.All(await db.IvPeriodCloseHdrs.ToArrayAsync(), h => Assert.Equal(IvPeriodCloseStatuses.Reopened, h.Status));
            Assert.Empty(await db.IvPeriodCloseBals.ToArrayAsync());
        }

        var julyReclose = await svc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = JulyFrom, PeriodTo = JulyTo });
        Assert.True(julyReclose.Succeeded, julyReclose.ErrorMessage);
        var augustReclose = await svc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = AugustFrom, PeriodTo = AugustTo });
        Assert.True(augustReclose.Succeeded, augustReclose.ErrorMessage);
    }

    [Fact]
    public async Task New_period_refuses_when_all_earlier_periods_are_reopened()
    {
        await SeedPileAsync("A100", 0m);
        var svc = CreateService();
        var june = await svc.CloseAsync(new IvPeriodCloseRequest
        {
            PeriodFrom = new DateTime(2026, 6, 1), PeriodTo = new DateTime(2026, 6, 30)
        });
        Assert.True(june.Succeeded, june.ErrorMessage);
        var july = await svc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = JulyFrom, PeriodTo = JulyTo });
        Assert.True(july.Succeeded, july.ErrorMessage);
        Assert.True((await svc.ReopenAsync(new IvPeriodCloseRequest
        {
            Id = july.Id, RowVersion = string.Empty, ReopenReason = "Correct both months"
        })).Succeeded);
        Assert.True((await svc.ReopenAsync(new IvPeriodCloseRequest
        {
            Id = june.Id, RowVersion = string.Empty, ReopenReason = "Correct both months"
        })).Succeeded);

        var august = await svc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = AugustFrom, PeriodTo = AugustTo });
        Assert.False(august.Succeeded);
        Assert.Contains("earlier", august.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(2, await db.IvPeriodCloseHdrs.CountAsync());
        Assert.All(await db.IvPeriodCloseHdrs.ToArrayAsync(), h => Assert.Equal(IvPeriodCloseStatuses.Reopened, h.Status));
    }

    [Fact]
    public async Task Reclose_refuses_if_a_later_period_was_left_closed()
    {
        await SeedPileAsync("A100", 0m);
        var svc = CreateService();
        var july = await svc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = JulyFrom, PeriodTo = JulyTo });
        Assert.True(july.Succeeded, july.ErrorMessage);
        var august = await svc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = AugustFrom, PeriodTo = AugustTo });
        Assert.True(august.Succeeded, august.ErrorMessage);
        // Model an invalid state left by a previous version: July is reopened while August is closed.
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var header = await db.IvPeriodCloseHdrs.SingleAsync(h => h.Id == july.Id);
            header.Status = IvPeriodCloseStatuses.Reopened;
            await db.SaveChangesAsync();
        }

        var result = await svc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = JulyFrom, PeriodTo = JulyTo });
        Assert.False(result.Succeeded);
        Assert.Contains("later", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(IvPeriodCloseStatuses.Reopened, (await verify.IvPeriodCloseHdrs.SingleAsync(h => h.Id == july.Id)).Status);
        Assert.Equal(IvPeriodCloseStatuses.Closed, (await verify.IvPeriodCloseHdrs.SingleAsync(h => h.Id == august.Id)).Status);
    }

    [Fact]
    public async Task Reopen_clears_lines_and_reclose_regenerates()
    {
        await SeedPileAsync("A100", 100m);
        var svc = CreateService();
        Assert.True((await svc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = JulyFrom, PeriodTo = JulyTo })).Succeeded);
        var legacyHeader = Assert.Single((await svc.ListAsync()).ListPage!.Headers);
        Assert.False(legacyHeader.HasAuthoritativeValuation);
        Assert.Null(legacyHeader.TotalAdjustmentValue);

        var reopen = await svc.ReopenAsync(new IvPeriodCloseRequest
        {
            Id = 1,
            RowVersion = string.Empty,
            ReopenReason = "Wrong period"
        });
        Assert.True(reopen.Succeeded, reopen.ErrorMessage);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var header = await db.IvPeriodCloseHdrs.SingleAsync();
            Assert.Equal(IvPeriodCloseStatuses.Reopened, header.Status);
            Assert.Equal(1, header.ReopenCount);
            Assert.Equal(1, header.LastReopenLineCount);
            Assert.Equal(0, await db.IvPeriodCloseBals.CountAsync());
        }

        // Re-close regenerates the snapshot on the same header row.
        var reclose = await svc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = JulyFrom, PeriodTo = JulyTo });
        Assert.True(reclose.Succeeded, reclose.ErrorMessage);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var header = await db.IvPeriodCloseHdrs.SingleAsync();
            Assert.Equal(IvPeriodCloseStatuses.Closed, header.Status);
            Assert.Equal(1, await db.IvPeriodCloseBals.CountAsync());
        }
    }

    [Fact]
    public async Task Reopen_requires_a_reason()
    {
        await SeedPileAsync("A100", 100m);
        var svc = CreateService();
        Assert.True((await svc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = JulyFrom, PeriodTo = JulyTo })).Succeeded);

        var reopen = await svc.ReopenAsync(new IvPeriodCloseRequest { Id = 1, RowVersion = string.Empty });
        Assert.False(reopen.Succeeded);
        Assert.Contains("reason", reopen.ErrorMessage);
    }

    [Fact]
    public async Task Reopen_out_of_order_refused()
    {
        await SeedPileAsync("A100", 0m);
        var svc = CreateService();
        Assert.True((await svc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = JulyFrom, PeriodTo = JulyTo })).Succeeded);
        Assert.True((await svc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = AugustFrom, PeriodTo = AugustTo })).Succeeded);

        var reopen = await svc.ReopenAsync(new IvPeriodCloseRequest { Id = 1, RowVersion = string.Empty, ReopenReason = "Wrong" });
        Assert.False(reopen.Succeeded);
        Assert.Contains("later period", reopen.ErrorMessage);
    }

    // ── Menu gating and tenant isolation ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Inquiry_requires_the_inquiry_menu_not_the_action_menu()
    {
        await SeedPileAsync("A100", 100m);
        var svc = CreateService(denyInquiry: true);
        Assert.True((await svc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = JulyFrom, PeriodTo = JulyTo })).Succeeded);

        var inquiry = await svc.InquiryAsync(1);
        Assert.False(inquiry.Succeeded);
        Assert.Contains("Not authorized", inquiry.ErrorMessage);
    }

    [Fact]
    public async Task Tenant_isolation_another_company_pile_is_excluded()
    {
        await SeedPileAsync("A100", 100m);
        await using (var seedDb = await _factory.CreateDbContextAsync())
        {
            seedDb.IvWarehouses.Add(new IvWarehouse { CompanyCode = "OTHER", BranchCode = "HQ", WarehouseCode = "MAIN", IsActive = true });
            seedDb.IvStockMasters.Add(new IvStockMaster
            {
                CompanyCode = "OTHER",
                ICode = "X",
                IClassCode = "RAW",
                StdUom = "EA",
                StockControl = true,
                IsActive = true
            });
            await seedDb.SaveChangesAsync();
        }

        var result = await CreateService().CloseAsync(new IvPeriodCloseRequest { PeriodFrom = JulyFrom, PeriodTo = JulyTo });
        Assert.True(result.Succeeded, result.ErrorMessage);

        await using var db = await _factory.CreateDbContextAsync();
        var lines = await db.IvPeriodCloseBals.ToListAsync();
        Assert.All(lines, l => Assert.Equal("A100", l.ICode));
    }

    [Fact]
    public async Task View_price_denied_masks_period_close_values_in_all_readers()
    {
        await SeedPileAsync("A100", 100m);
        var result = await CreateService().CloseAsync(new IvPeriodCloseRequest { PeriodFrom = JulyFrom, PeriodTo = JulyTo });
        Assert.True(result.Succeeded, result.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var header = await db.IvPeriodCloseHdrs.SingleAsync();
            header.TotalOpeningValue = 1m;
            header.TotalInValue = 2m;
            header.TotalOutValue = 3m;
            header.TotalClosingValue = 4m;
            header.LastReopenClosingValue = 5m;
            var line = await db.IvPeriodCloseBals.SingleAsync();
            line.UnitPrice = 6m;
            line.ClosingValue = 600m;
            await db.SaveChangesAsync();
        }
        var restricted = CreateService(denyPrice: true);
        void AssertMasked(IvPeriodCloseHeaderRow header)
        {
            Assert.Null(header.TotalOpeningValue);
            Assert.Null(header.TotalInValue);
            Assert.Null(header.TotalOutValue);
            Assert.Null(header.TotalAdjustmentValue);
            Assert.Null(header.TotalClosingValue);
            Assert.Null(header.LastReopenClosingValue);
        }
        AssertMasked(Assert.Single((await restricted.ListAsync()).ListPage!.Headers));
        AssertMasked(Assert.Single((await restricted.ListInquiryPeriodsAsync()).ListPage!.Headers));
        var document = (await restricted.GetAsync(result.Id)).Document!;
        AssertMasked(document.Header);
        var documentLine = Assert.Single(document.Lines);
        Assert.Equal(100m, documentLine.ClosingQty);
        Assert.Null(documentLine.UnitPrice);
        Assert.Null(documentLine.ClosingValue);
        var inquiry = (await restricted.InquiryAsync(result.Id)).InquiryPage!;
        AssertMasked(inquiry.Header);
        var inquiryLine = Assert.Single(inquiry.Lines);
        Assert.Equal(100m, inquiryLine.ClosingQty);
        Assert.Null(inquiryLine.UnitPrice);
        Assert.Null(inquiryLine.ClosingValue);
    }

    // ── Fixture ──────────────────────────────────────────────────────────────────────────────────

    private IvInventoryReconciliationService CreateReconciliation()
    {
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        return new IvInventoryReconciliationService(_factory, InventoryTenantTestHelper.CreateTenantContext(), access.Object);
    }

    private IvPeriodCloseService CreateService(bool denyInquiry = false, bool denyPrice = false)
    {
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        if (denyInquiry)
        {
            access.Setup(x => x.CanAsync(MenuCodes.InventoryPeriodCloseInq, PermissionCodes.Access, It.IsAny<CancellationToken>()))
                .ReturnsAsync(false);
        }
        if (denyPrice)
        {
            access.Setup(x => x.CanAsync(It.IsAny<string>(), PermissionCodes.ViewPrice, It.IsAny<CancellationToken>()))
                .ReturnsAsync(false);
        }

        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var reconciliation = new IvInventoryReconciliationService(_factory, tenant, access.Object);

        return new IvPeriodCloseService(
            _factory,
            tenant,
            access.Object,
            new FixedCurrentDateService(Today),
            reconciliation,
            NullLogger<IvPeriodCloseService>.Instance);
    }

    private async Task<int> SeedPileAsync(string iCode, decimal qty)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var bal = new IvBalLoc
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            ICode = iCode,
            WhCode = "MAIN",
            LocCode = "BIN1",
            LotNo = string.Empty,
            IStatus = "ACTIVE",
            StdQty = qty,
            StdUom = "EA",
            TransDate = Today.AddDays(-1),
            UnitPrice = 5m
        };
        db.IvBalLocs.Add(bal);
        await db.SaveChangesAsync();
        return bal.Id;
    }

    private async Task SetPileQuantityAsync(int balLocId, decimal qty)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var bal = await db.IvBalLocs.SingleAsync(x => x.Id == balLocId);
        bal.StdQty = qty;
        await db.SaveChangesAsync();
    }

    private async Task SeedIssueAsync(int balLocId, DateTime date, decimal qty)
    {
        await using var db = await _factory.CreateDbContextAsync();
        db.IvTrxHistories.Add(new IvTrxHistory
        {
            CompanyCode = "DEMO", BranchCode = "HQ", BatchNo = 1, TrxLineNo = 1,
            TrxDtTime = date, TrxType = IvTrxTypes.MiscellaneousIssue,
            BatchStatus = IvBatchStatuses.Posted, ICode = "A100", FromBalLocId = balLocId,
            FrWarehouse = "MAIN", FrLocation = "BIN1", FrStdQty = qty, FrStdUom = "EA", IStatus = "ACTIVE"
        });
        await db.SaveChangesAsync();
    }

    private async Task SeedHistoryAsync(
        int balLocId,
        string trxType,
        DateTime date,
        decimal inQty,
        int batchNo = 1,
        short lineNo = 1,
        string toLoc = "BIN1")
    {
        await using var db = await _factory.CreateDbContextAsync();
        db.IvTrxHistories.Add(new IvTrxHistory
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            BatchNo = batchNo,
            TrxLineNo = lineNo,
            TrxDtTime = date,
            TrxType = trxType,
            BatchStatus = IvBatchStatuses.Posted,
            ICode = "A100",
            ToBalLocId = balLocId,
            ToWarehouse = "MAIN",
            ToLocation = toLoc,
            ToStdQty = inQty,
            ToStdUom = "EA",
            IStatus = "ACTIVE"
        });
        await db.SaveChangesAsync();
    }
}
