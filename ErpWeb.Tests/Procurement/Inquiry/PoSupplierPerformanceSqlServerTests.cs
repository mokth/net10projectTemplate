using System.Data;
using System.Data.Common;
using System.Collections.Concurrent;
using System.Diagnostics;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Numbering;
using ErpWeb.Core.Purchase;
using ErpWeb.Core.Services;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Purchase;
using ErpWeb.Model.Entities.Sales;
using ErpWeb.Model.Repositories.Inventory;
using ErpWeb.Model.Repositories.Purchase;
using ErpWeb.Tests.Infrastructure.Helpers;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit.Abstractions;

namespace ErpWeb.Tests.Procurement.Inquiry;

[Trait(TestCategories.Name, TestCategories.Purchase)]
[Trait(TestCategories.Name, TestCategories.SqlServer)]
public sealed class PoSupplierPerformanceSqlServerTests(ITestOutputHelper output)
{
    private static readonly DateTime Due = new(2026, 12, 10);
    private static readonly DateTime Today = new(2026, 12, 16);
    private const string PoNo = "SUPPERF-PO";
    private const string ItemCode = "SUPPERF";

    [LegacySqlScratchFact]
    public async Task Posted_receipt_and_return_change_evidence_and_rollback_restores_it_in_both_isolation_modes()
    {
        var connection = LegacySqlScratchConnection.Get()!;
        var factory = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(connection).Options);
        await using (var db = factory.CreateDbContext())
        {
            await db.Database.EnsureCreatedAsync();
            db.AddRange(
                new Company { CompanyCode = "DEMO", CompanyName = "Synthetic company", CurrencyCode = "MYR", IsActive = true },
                new SaCurrency { CompanyCode = "DEMO", CurrCode = "MYR", IsActive = true },
                new MsUom { CompanyCode = "DEMO", UomCode = "EA", IsActive = true },
                new IvClass { CompanyCode = "DEMO", IClassCode = "RAW", IsActive = true },
                new IvStatus { CompanyCode = "DEMO", IStatus = "ACTIVE", IsActive = true },
                new IvWarehouse { CompanyCode = "DEMO", BranchCode = "HQ", WarehouseCode = "MAIN", IsActive = true },
                new IvLocation { CompanyCode = "DEMO", BranchCode = "HQ", WarehouseCode = "MAIN", LocCode = "BIN1", IsActive = true },
                new PoSupplier { CompanyCode = "DEMO", BranchCode = "HQ", SuppCode = "SUP01", SuppName = "Supplier 1",
                    Currency = "MYR", Country = "MY", GlCode = "AP001", IsActive = true },
                new IvStockMaster
                {
                    CompanyCode = "DEMO", ICode = ItemCode, IDesc = "Synthetic item", IClassCode = "RAW",
                    StdUom = "EA", PurUom = "EA", PurStdPackSize = 1m, PurchasePrice = 25m,
                    DefWarehouse = "MAIN", DefLocation = "BIN1", StockControl = true, IsActive = true
                },
                new PoOrder
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", PoNo = PoNo, PoRelNo = 1, PoDate = Due,
                    Status = PoOrderStatuses.New, VendCode = "SUP01", VendName = "Supplier 1", CurCode = "MYR",
                    Details =
                    [
                        new PoOrderDetail
                        {
                            CompanyCode = "DEMO", BranchCode = "HQ", PoNo = PoNo, PoRelNo = 1, Line = 1, ICode = ItemCode,
                            PurchaseUom = "EA", StdUom = "EA", PackSz = 1m, PoPurQty = 100m, PoQty = 100m,
                            BalanceQty = 100m, PoUnitPrice = 25m, CurCode = "MYR", EtaDate = Due, ToWarehouse = "MAIN"
                        }
                    ]
                });
            await db.SaveChangesAsync();
        }

        var monitor = new ObserveInquiryCommands();
        var readFactory = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(connection)
            .AddInterceptors(monitor, new RejectInquirySaves()).Options);
        var tenant = InventoryTenantTestHelper.CreateTenantContext("DEMO", "HQ", "MAIN", "buyer");
        var current = new Mock<ICurrentUserService>();
        current.SetupGet(user => user.SubjectUid).Returns("1");
        var rights = new Mock<IAccessRightService>();
        rights.Setup(service => service.RefreshPermissionsAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        rights.Setup(service => service.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var dates = new FixedCurrentDateService(Today);
        var guard = DisabledProcurementApprovalGuard.Instance;
        var inquiry = new PoSupplierPerformanceService(readFactory, tenant, current.Object, rights.Object, dates, guard,
            Mock.Of<IPurchaseSourcingFeatureGuard>(), Options.Create(new PoOrderOptions()), new EphemeralDataProtectionProvider(),
            NullLogger<PoSupplierPerformanceService>.Instance);
        var stock = new IvStockMasterRepository(factory);
        var common = new IvStockCommonRepository(factory);
        var transactions = new IvStockTransactionRepository();
        var postingRepo = new IvStockPostingRepository();
        var posting = new IvInventoryPostingService(factory, tenant, rights.Object, postingRepo, common, new PoOrderRepository(),
            NullLogger<IvInventoryPostingService>.Instance, currentDate: dates, approval: guard);
        var receipt = new IvGoodsReceiptService(factory, tenant, rights.Object, new RunningNumberService(), dates,
            stock, common, transactions, postingRepo, posting, NullLogger<IvGoodsReceiptService>.Instance, approval: guard);
        var vendorReturn = new IvVendorReturnService(factory, tenant, rights.Object, new RunningNumberService(), dates,
            stock, common, transactions, postingRepo, posting, NullLogger<IvVendorReturnService>.Instance);
        var query = new PoSupplierPerformanceQuery { Mode = PoSupplierPerformanceMode.ByItem, ItemCode = ItemCode };

        var before = await SummaryAsync(0m, 0m);
        var draft = await receipt.SaveNewAsync(new IvGoodsReceiptSaveRequest
        {
            TrxType = IvTrxTypes.GoodsReceive, TrxDate = Due,
            Lines =
            [
                new() { PoNo = PoNo, PoRelNo = 1, PoLineNo = 1, ToRecvQty = 100m, ToWarehouse = "MAIN", ToLocation = "BIN1" }
            ]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        var posted = await receipt.PostAsync([draft.BatchNo]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        var after = await SummaryAsync(100m, 100m);
        var stale = await inquiry.GetDetailsAsync(query, before.EvidenceToken, "S:SUP01", PoSupplierPerformanceSection.Delivery,
            PoSupplierPerformanceMetric.Otif, 0, 200);
        Assert.Equal(IvMasterErrorCode.Concurrency, stale.ErrorCode);
        Assert.Null(stale.Data);

        await EnableSnapshotAsync(connection);
        int balanceId;
        await using (var db = factory.CreateDbContext())
            balanceId = await db.IvBalLocs.Where(row => row.CompanyCode == "DEMO" && row.BranchCode == "HQ" && row.ICode == ItemCode)
                .Select(row => row.Id).SingleAsync();
        var returnDraft = await vendorReturn.SaveNewAsync(new IvVendorReturnSaveRequest
        {
            TrxDate = Due.AddDays(1),
            Lines =
            [
                new() { PoNo = PoNo, PoRelNo = 1, PoLineNo = 1, ICode = ItemCode, FromBalLocId = balanceId,
                    FrWarehouse = "MAIN", FrLocation = "BIN1", Quantity = 10m, Uom = "EA",
                    IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 25m }
            ]
        });
        Assert.True(returnDraft.Succeeded, returnDraft.ErrorMessage);
        var returned = await vendorReturn.PostAsync([returnDraft.BatchNo]);
        Assert.True(returned.Succeeded, returned.ErrorMessage);
        var afterReturn = await SummaryAsync(100m, 0m);
        var returnSection = Assert.Single(Assert.Single(afterReturn.Suppliers).Sections,
            section => section.Section == PoSupplierPerformanceSection.Returns);
        Assert.Equal(100m, Assert.Single(returnSection.Figures,
            figure => figure.Metric == PoSupplierPerformanceMetric.ReturnIncidence).Value);
        Assert.Equal(IvMasterErrorCode.Concurrency, (await inquiry.GetDetailsAsync(query, after.EvidenceToken, "S:SUP01",
            PoSupplierPerformanceSection.Delivery, PoSupplierPerformanceMetric.InFull, 0, 200)).ErrorCode);

        var paused = monitor.PauseAfterSnapshotRead();
        var reading = inquiry.CompareItemAsync(query);
        IvVendorReturnOperationResult undoReturn;
        try
        {
            await paused.Reached.Task.WaitAsync(TimeSpan.FromSeconds(5));
            undoReturn = await vendorReturn.RollbackAsync([returnDraft.BatchNo]);
        }
        finally
        {
            paused.Continue.TrySetResult();
            await reading;
        }
        Assert.True(undoReturn.Succeeded, undoReturn.ErrorMessage);
        var duringReturnUndo = await reading;
        Assert.True(duringReturnUndo.Succeeded, duringReturnUndo.Message);
        var duringDelivery = Assert.Single(Assert.Single(duringReturnUndo.Data!.Suppliers).Sections,
            section => section.Section == PoSupplierPerformanceSection.Delivery);
        Assert.Equal(0m, Assert.Single(duringDelivery.Figures, figure => figure.Metric == PoSupplierPerformanceMetric.InFull).Value);
        await SummaryAsync(100m, 100m);
        var undoReceipt = await receipt.RollbackAsync([draft.BatchNo]);
        Assert.True(undoReceipt.Succeeded, undoReceipt.ErrorMessage);
        await SummaryAsync(0m, 0m);
        var repost = await receipt.PostAsync([draft.BatchNo]);
        Assert.True(repost.Succeeded, repost.ErrorMessage);
        var restored = await SummaryAsync(100m, 100m);
        var page = await inquiry.GetDetailsAsync(query, restored.EvidenceToken, "S:SUP01", PoSupplierPerformanceSection.Delivery,
            PoSupplierPerformanceMetric.Otif, 0, 200);
        Assert.True(page.Succeeded, page.Message);
        Assert.Single(page.Data!.Rows, row => row.DocumentType == IvTrxTypes.GoodsReceive);

        using (var cancellation = new CancellationTokenSource())
        {
            var interrupted = monitor.PauseAfterSnapshotRead();
            var pending = inquiry.CompareItemAsync(query, cancellation.Token);
            try
            {
                await interrupted.Reached.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                await cancellation.CancelAsync();
            }
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
        }
        await SummaryAsync(100m, 100m);

        var beforeInvoice = await inquiry.CompareItemAsync(query);
        var invoicePause = monitor.PauseAfterSnapshotRead();
        var beforeCommit = inquiry.CompareItemAsync(query);
        try
        {
            await invoicePause.Reached.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await using var db = factory.CreateDbContext();
            db.PoInvoices.Add(Invoice("SUPPERF-INV-01", PoInvoiceTypes.Invoice, 100m));
            await db.SaveChangesAsync();
        }
        finally
        {
            invoicePause.Continue.TrySetResult();
        }
        var duringInvoice = await beforeCommit;
        Assert.Equal(PoSupplierPerformanceState.NoData, InvoiceSection(duringInvoice).State);
        Assert.Equal(IvMasterErrorCode.Concurrency, (await inquiry.GetDetailsAsync(query, beforeInvoice.Data!.EvidenceToken,
            "S:SUP01", PoSupplierPerformanceSection.Delivery, null, 0, 50)).ErrorCode);
        var originalInvoice = await inquiry.CompareItemAsync(query);
        Assert.Equal(10m, Price(originalInvoice));

        await using (var db = factory.CreateDbContext())
        {
            var replacement = Invoice("SUPPERF-INV-02", PoInvoiceTypes.Invoice, 100m);
            var original = await db.PoInvoices.SingleAsync(invoice => invoice.DocNo == "SUPPERF-INV-01");
            original.DeletedAtUtc = Today;
            db.PoInvoices.Add(replacement);
            await db.SaveChangesAsync();
        }
        var replacementInvoice = await inquiry.CompareItemAsync(query);
        Assert.Equal(10m, Price(replacementInvoice));
        Assert.Equal(IvMasterErrorCode.Concurrency, (await inquiry.GetDetailsAsync(query, originalInvoice.Data!.EvidenceToken,
            "S:SUP01", PoSupplierPerformanceSection.InvoicePrices, null, 0, 50)).ErrorCode);

        await using (var db = factory.CreateDbContext())
        {
            var credit = Invoice("SUPPERF-CN-01", PoInvoiceTypes.CreditNote, 20m);
            credit.InvNo = "SUPPERF-INV-02";
            Assert.Single(credit.Details).ReferencedInvoiceLineNo = 1;
            db.PoInvoices.Add(credit);
            await db.SaveChangesAsync();
        }
        var credited = await inquiry.CompareItemAsync(query);
        Assert.Equal(8m, Price(credited));
        var creditPause = monitor.PauseAfterSnapshotRead();
        var beforeRollback = inquiry.CompareItemAsync(query);
        try
        {
            await creditPause.Reached.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await using var db = factory.CreateDbContext();
            var credit = await db.PoInvoices.SingleAsync(invoice => invoice.DocNo == "SUPPERF-CN-01");
            credit.DeletedAtUtc = Today;
            await db.SaveChangesAsync();
        }
        finally
        {
            creditPause.Continue.TrySetResult();
        }
        Assert.Equal(8m, Price(await beforeRollback));
        Assert.Equal(10m, Price(await inquiry.CompareItemAsync(query)));
        Assert.Equal(IvMasterErrorCode.Concurrency, (await inquiry.GetDetailsAsync(query, credited.Data!.EvidenceToken,
            "S:SUP01", PoSupplierPerformanceSection.InvoicePrices, null, 0, 50)).ErrorCode);

        Assert.Contains(IsolationLevel.Serializable, monitor.IsolationLevels);
        Assert.Contains(IsolationLevel.Snapshot, monitor.IsolationLevels);
        Assert.NotEmpty(monitor.Commands);
        Assert.All(monitor.Commands, command => Assert.DoesNotMatch(
            @"(?i)\b(INSERT\s+INTO|UPDATE\s+\[|DELETE\s+FROM|MERGE\s+INTO|ALTER\s+TABLE)\b", command));

        static PoInvoice Invoice(string document, string type, decimal amount) => new()
        {
            CompanyCode = "DEMO", BranchCode = "HQ", DocNo = document, DocDate = Due, Type = type, Status = PoInvoiceStatuses.Posted,
            VendorCode = "SUP01", VendorName = "Supplier 1", Currency = "MYR", CurrRate = 1m,
            Details =
            [
                new() { CompanyCode = "DEMO", BranchCode = "HQ", DocNo = document, Line = 1, ICode = ItemCode, Qty = 10m,
                    StdQty = 10m, StdUom = "EA", SellingUom = "EA", StdCustPsize = 1m, NetAmount = amount }
            ]
        };

        static PoSupplierPerformanceSectionSummary InvoiceSection(IvMasterOperationResult<PoSupplierPerformanceSummary> result)
        {
            Assert.True(result.Succeeded, result.Message);
            return Assert.Single(Assert.Single(result.Data!.Suppliers).Sections,
                section => section.Section == PoSupplierPerformanceSection.InvoicePrices);
        }

        static decimal? Price(IvMasterOperationResult<PoSupplierPerformanceSummary> result) =>
            Assert.Single(InvoiceSection(result).Figures, figure => figure.Metric == PoSupplierPerformanceMetric.WeightedPrice).Value;

        async Task<PoSupplierPerformanceSummary> SummaryAsync(decimal otif, decimal inFull)
        {
            var summary = await inquiry.CompareItemAsync(query);
            Assert.True(summary.Succeeded, summary.Message);
            var delivery = Assert.Single(Assert.Single(summary.Data!.Suppliers).Sections,
                section => section.Section == PoSupplierPerformanceSection.Delivery);
            Assert.Equal(PoSupplierPerformanceState.Available, delivery.State);
            Assert.Equal(otif, Assert.Single(delivery.Figures, figure => figure.Metric == PoSupplierPerformanceMetric.Otif).Value);
            Assert.Equal(inFull, Assert.Single(delivery.Figures, figure => figure.Metric == PoSupplierPerformanceMetric.InFull).Value);
            return summary.Data;
        }
    }

    [LegacySqlScratchFact]
    public async Task Five_concurrent_twelve_month_refreshes_finish_within_budget_in_both_read_modes()
    {
        const string company = "LOAD";
        const string item = "PERF-LOAD";
        var connection = LegacySqlScratchConnection.Get()!;
        var factory = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(connection).Options);
        await using (var db = factory.CreateDbContext())
        {
            await db.Database.EnsureCreatedAsync();
            db.Add(new Company { CompanyCode = company, CompanyName = "Synthetic load", CurrencyCode = "MYR", IsActive = true });
            db.Add(new IvStockMaster { CompanyCode = company, ICode = item, IDesc = "Load item", StdUom = "EA",
                PurUom = "EA", PurStdPackSize = 1m, StockControl = true, IsActive = true });
            for (var supplier = 1; supplier <= 20; supplier++)
            {
                var code = $"SUP{supplier:D2}";
                for (var order = 1; order <= 10; order++)
                {
                    var number = $"LOAD-{supplier:D2}-{order:D2}";
                    var due = Today.AddMonths(-order).AddDays(-1);
                    db.Add(new PoOrder
                    {
                        CompanyCode = company, BranchCode = "HQ", PoNo = number, PoRelNo = 1, PoDate = due.AddDays(-7),
                        Status = PoOrderStatuses.New, VendCode = code, VendName = code, CurCode = "MYR",
                        Details = Enumerable.Range(1, 5).Select(line => new PoOrderDetail
                        {
                            CompanyCode = company, BranchCode = "HQ", PoNo = number, PoRelNo = 1, Line = (short)line,
                            ICode = item, PurchaseUom = "EA", StdUom = "EA", PackSz = 1m, PoPurQty = 10m,
                            PoQty = 10m, BalanceQty = 10m, PoUnitPrice = 25m, CurCode = "MYR", EtaDate = due
                        }).ToList()
                    });
                }
                var invoice = $"LOAD-INV-{supplier:D2}";
                db.Add(new PoInvoice
                {
                    CompanyCode = company, BranchCode = "HQ", DocNo = invoice, VendorCode = code, VendorName = code,
                    DocDate = Today.AddDays(-2), Currency = "MYR", CurrRate = 1m, Type = PoInvoiceTypes.Invoice,
                    Status = PoInvoiceStatuses.Posted,
                    Details = Enumerable.Range(1, supplier == 1 ? 26 : 25).Select(line => new PoInvoiceDetail
                    {
                        CompanyCode = company, BranchCode = "HQ", DocNo = invoice, Line = (short)line, ICode = item,
                        Qty = 1m, StdQty = 1m, StdCustPsize = 1m, StdUom = "EA", SellingUom = "EA", NetAmount = 25m
                    }).ToList()
                });
            }
            await db.SaveChangesAsync();
        }

        var rights = new Mock<IAccessRightService>();
        rights.Setup(service => service.RefreshPermissionsAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        rights.Setup(service => service.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var current = new Mock<ICurrentUserService>();
        current.SetupGet(service => service.SubjectUid).Returns("2");
        var query = new PoSupplierPerformanceQuery { Mode = PoSupplierPerformanceMode.ByItem, ItemCode = item,
            DateFrom = Today.AddMonths(-12), DateTo = Today };

        try
        {
            foreach (var mode in new[] { IsolationLevel.Serializable, IsolationLevel.Snapshot })
            {
                await SetSnapshotAsync(connection, mode == IsolationLevel.Snapshot);
                await RefreshAsync(mode, "first");
                await Task.WhenAll(Enumerable.Range(1, 5).Select(worker => RefreshAsync(mode, $"warm {worker}")));

                var monitor = new ObserveInquiryCommands();
                var barrier = monitor.PauseAfterOrderRead(mode);
                var reader = RefreshAsync(mode, "competing writer", monitor);
                Task<int>? writer = null;
                var timer = new Stopwatch();
                try
                {
                    await barrier.Reached.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    await using var db = factory.CreateDbContext();
                    timer.Start();
                    writer = db.PoOrders.Where(order => order.CompanyCode == company && order.PoNo == "LOAD-01-01")
                        .ExecuteUpdateAsync(update => update.SetProperty(order => order.VendName, order => order.VendName));
                    if (mode == IsolationLevel.Snapshot)
                        Assert.Equal(1, await writer.WaitAsync(TimeSpan.FromSeconds(3)));
                    else
                        await Task.WhenAny(writer, Task.Delay(150));
                    barrier.Continue.TrySetResult();
                    Assert.Equal(1, await writer.WaitAsync(TimeSpan.FromSeconds(8)));
                    output.WriteLine($"{mode} writer elapsed {timer.Elapsed.TotalMilliseconds:F0} ms.");
                }
                finally
                {
                    barrier.Continue.TrySetResult();
                    await reader;
                }
            }
        }
        finally
        {
            await SetSnapshotAsync(connection, enabled: false);
        }

        async Task RefreshAsync(IsolationLevel isolation, string name, ObserveInquiryCommands? monitor = null)
        {
            monitor ??= new ObserveInquiryCommands();
            var saveMonitor = new RejectInquirySaves();
            var readFactory = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(connection)
                .AddInterceptors(monitor, saveMonitor).Options);
            var inquiry = new PoSupplierPerformanceService(readFactory,
                InventoryTenantTestHelper.CreateTenantContext(company, "HQ", "MAIN", "load-buyer"),
                current.Object, rights.Object, new FixedCurrentDateService(Today), DisabledProcurementApprovalGuard.Instance,
                Mock.Of<IPurchaseSourcingFeatureGuard>(), Options.Create(new PoOrderOptions()), new EphemeralDataProtectionProvider(),
                NullLogger<PoSupplierPerformanceService>.Instance);
            var started = Stopwatch.StartNew();
            var result = await inquiry.CompareItemAsync(query);
            output.WriteLine($"{isolation} {name} elapsed {started.Elapsed.TotalMilliseconds:F0} ms, {monitor.Commands.Count} commands.");
            Assert.True(result.Succeeded, result.Message);
            Assert.True(started.Elapsed < TimeSpan.FromSeconds(10), $"Elapsed {started.Elapsed}.");
            Assert.Contains(isolation, monitor.IsolationLevels);
            Assert.Equal(20, result.Data!.Suppliers.Count);
            var figures = result.Data.Suppliers.SelectMany(supplier => supplier.Sections).SelectMany(section => section.Figures);
            Assert.Equal(1000m, figures.Where(figure => figure.Metric == PoSupplierPerformanceMetric.DueLines).Sum(figure => figure.Value));
            Assert.Equal(501m, figures.Where(figure => figure.Metric == PoSupplierPerformanceMetric.InvoiceSamples).Sum(figure => figure.Value));
            Assert.All(monitor.Commands, command => Assert.Matches(@"(?i)\A\s*SELECT\b", command));
        }
    }

    private static Task EnableSnapshotAsync(string connectionString) => SetSnapshotAsync(connectionString, enabled: true);

    private static async Task SetSnapshotAsync(string connectionString, bool enabled)
    {
        var target = new SqlConnectionStringBuilder(connectionString);
        Assert.Matches(@"\ACodex_ReplayNeutral_Test_[0-9a-f]{12}\z", target.InitialCatalog);
        var catalog = target.InitialCatalog;
        target.InitialCatalog = "master";
        await using var server = new SqlConnection(target.ConnectionString);
        await server.OpenAsync();
        await using var command = server.CreateCommand();
        command.CommandText = $"ALTER DATABASE [{catalog}] SET ALLOW_SNAPSHOT_ISOLATION {(enabled ? "ON" : "OFF")}";
        await command.ExecuteNonQueryAsync();
    }

    private sealed class ObserveInquiryCommands : DbCommandInterceptor
    {
        public sealed class ReadBarrier
        {
            public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private (IsolationLevel Isolation, bool OrderRead, ReadBarrier Barrier)? _pause;
        public ConcurrentQueue<string> Commands { get; } = new();
        public ConcurrentBag<IsolationLevel> IsolationLevels { get; } = new();

        public ReadBarrier PauseAfterSnapshotRead() => Pause(IsolationLevel.Snapshot, false);
        public ReadBarrier PauseAfterOrderRead(IsolationLevel isolation) => Pause(isolation, true);

        private ReadBarrier Pause(IsolationLevel isolation, bool orderRead)
        {
            var barrier = new ReadBarrier();
            _pause = (isolation, orderRead, barrier);
            return barrier;
        }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (_pause is { } pause && command.Transaction?.IsolationLevel == pause.Isolation
                && (!pause.OrderRead || command.CommandText.Contains("[PODetail]", StringComparison.OrdinalIgnoreCase)))
            {
                _pause = null;
                pause.Barrier.Reached.TrySetResult();
                await pause.Barrier.Continue.Task.WaitAsync(cancellationToken);
            }
            return result;
        }

        private void Observe(DbCommand command)
        {
            Commands.Enqueue(command.CommandText);
            if (command.Transaction is { } transaction) IsolationLevels.Add(transaction.IsolationLevel);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Observe(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            Observe(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Observe(command);
            return ValueTask.FromResult(result);
        }
    }

    private sealed class RejectInquirySaves : SaveChangesInterceptor
    {
        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result) =>
            throw new InvalidOperationException("Inquiry attempted SaveChanges.");

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Inquiry attempted SaveChangesAsync.");
    }
}
