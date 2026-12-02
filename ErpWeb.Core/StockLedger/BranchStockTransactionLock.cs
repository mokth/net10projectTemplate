using System.Data.Common;
using System.Diagnostics;
using ErpWeb.Model.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace ErpWeb.Core.StockLedger;

public readonly record struct BranchStockLockAcquiredEvent(
    DbTransaction Transaction,
    string Resource,
    double WaitMs,
    int ResultCode,
    long AcquiredTimestamp);

public interface IBranchStockTransactionLock
{
    Task AcquireAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        CancellationToken cancellationToken = default);
}

public sealed class BranchStockTransactionLock : IBranchStockTransactionLock
{
    public const int DefaultTimeoutMs = 15_000;
    public static int TimeoutMs { get; set; } = DefaultTimeoutMs;

    private static readonly AsyncLocal<Action<BranchStockLockAcquiredEvent>?> Observer = new();

    public static IDisposable Observe(Action<BranchStockLockAcquiredEvent> onAcquired)
    {
        ArgumentNullException.ThrowIfNull(onAcquired);
        var previous = Observer.Value;
        Observer.Value = onAcquired;
        return new ObserverScope(previous);
    }

    public static string ResourceName(string companyCode, string branchCode) =>
        $"STOCK_WRITE|{companyCode.Trim().ToUpperInvariant()}|{branchCode.Trim().ToUpperInvariant()}";

    public async Task AcquireAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        CancellationToken cancellationToken = default)
    {
        if (!db.Database.IsSqlServer())
            return;
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("The branch stock lock requires an active transaction.");

        var connection = db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
            await connection.OpenAsync(cancellationToken);

        var resource = ResourceName(companyCode, branchCode);
        var dbTransaction = db.Database.CurrentTransaction.GetDbTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = dbTransaction;
        command.CommandText = """
            DECLARE @result int;
            EXEC @result = sys.sp_getapplock
                @Resource = @resource,
                @LockMode = 'Exclusive',
                @LockOwner = 'Transaction',
                @LockTimeout = @timeoutMs;
            SELECT @result;
            """;
        command.Parameters.Add(new SqlParameter("@resource", resource));
        command.Parameters.Add(new SqlParameter("@timeoutMs", TimeoutMs));
        var observer = Observer.Value;
        var started = observer is not null ? Stopwatch.GetTimestamp() : 0L;
        var raw = await command.ExecuteScalarAsync(cancellationToken);
        var resultCode = Convert.ToInt32(raw, System.Globalization.CultureInfo.InvariantCulture);
        if (observer is not null)
        {
            var acquired = Stopwatch.GetTimestamp();
            observer(new BranchStockLockAcquiredEvent(
                dbTransaction,
                resource,
                Stopwatch.GetElapsedTime(started, acquired).TotalMilliseconds,
                resultCode,
                acquired));
        }
        if (resultCode < 0)
            throw new StockLedgerException(new(
                StockLedgerErrorCodes.StockBusy,
                "Another stock transaction is in progress for this branch. Retry the command.",
                Retryable: true));
    }

    private sealed class ObserverScope(Action<BranchStockLockAcquiredEvent>? previous) : IDisposable
    {
        public void Dispose() => Observer.Value = previous;
    }
}
