using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using EntityFrameworkCore.Sqlite.Concurrency.Models;

namespace EntityFrameworkCore.Sqlite.Concurrency;

/// <summary>
/// Interceptor for SQLite that handles WAL mode, busy timeouts, and transaction upgrades.
/// </summary>
public class SqliteConcurrencyInterceptor : DbCommandInterceptor, IDbConnectionInterceptor, IDbTransactionInterceptor
{
    private readonly SqliteConcurrencyOptions _options;
    private readonly string _connectionString;
    private readonly ILogger<SqliteConcurrencyInterceptor>? _logger;

    /// <summary>
    /// Gets the concurrency options configured for this interceptor.
    /// </summary>
    public SqliteConcurrencyOptions Options => _options;

    /// <summary>
    /// Initializes a new instance of the <see cref="SqliteConcurrencyInterceptor"/> class.
    /// </summary>
    /// <param name="options">The concurrency options.</param>
    /// <param name="connectionString">The connection string.</param>
    public SqliteConcurrencyInterceptor(SqliteConcurrencyOptions options, string connectionString)
    {
        _options = options;
        _connectionString = connectionString;
        // Ensure the write queue is created for this database with the configured capacity.
        SqliteConnectionEnhancer.GetWriteQueue(connectionString, options.WriteQueueCapacity);
        _logger = options.LoggerFactory?.CreateLogger<SqliteConcurrencyInterceptor>();
    }

    // --- Connection Management ---

    /// <inheritdoc />
    public void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        SqliteConnectionEnhancer.ApplyRuntimePragmas(connection, _options);
    }

    /// <inheritdoc />
    public Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        SqliteConnectionEnhancer.ApplyRuntimePragmas(connection, _options);
        return Task.CompletedTask;
    }

    // --- Command Interception ---

    /// <inheritdoc />
    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        UpgradeToBeginImmediate(command);
        return base.ReaderExecuting(command, eventData, result);
    }

    /// <inheritdoc />
    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        UpgradeToBeginImmediate(command);
        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    /// <inheritdoc />
    public override InterceptionResult<int> NonQueryExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
        UpgradeToBeginImmediate(command);
        return base.NonQueryExecuting(command, eventData, result);
    }

    /// <inheritdoc />
    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        UpgradeToBeginImmediate(command);
        return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }

    /// <inheritdoc />
    public override InterceptionResult<object> ScalarExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
    {
        UpgradeToBeginImmediate(command);
        return base.ScalarExecuting(command, eventData, result);
    }

    /// <inheritdoc />
    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
    {
        UpgradeToBeginImmediate(command);
        return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
    }

    // --- Command Failure Logging ---

    /// <inheritdoc />
    public override void CommandFailed(DbCommand command, CommandErrorEventData eventData)
    {
        LogCommandFailure(eventData.Exception, command.CommandText);
        base.CommandFailed(command, eventData);
    }

    /// <inheritdoc />
    public override Task CommandFailedAsync(DbCommand command, CommandErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        LogCommandFailure(eventData.Exception, command.CommandText);
        return base.CommandFailedAsync(command, eventData, cancellationToken);
    }

    private void LogCommandFailure(Exception? exception, string commandText)
    {
        if (_logger is null || exception is not SqliteException sqlEx) return;

        if (SqliteErrorCodes.IsBusySnapshot(sqlEx))
        {
            _logger.LogWarning(
                sqlEx,
                "SQLITE_BUSY_SNAPSHOT on command [{Command}]: the connection's read snapshot is stale — " +
                "another writer committed after this transaction began. The transaction will be rolled back " +
                "and retried from scratch. Extended error code: {ExtendedCode}.",
                TruncateCommand(commandText),
                sqlEx.SqliteExtendedErrorCode);
        }
        else if (SqliteErrorCodes.IsRetryableBusy(sqlEx))
        {
            _logger.LogWarning(
                sqlEx,
                "SQLITE_BUSY on command [{Command}]: the database is locked by another connection. " +
                "Will retry with backoff. Extended error code: {ExtendedCode}.",
                TruncateCommand(commandText),
                sqlEx.SqliteExtendedErrorCode);
        }
        else if (SqliteErrorCodes.IsLocked(sqlEx))
        {
            _logger.LogError(
                sqlEx,
                "SQLITE_LOCKED on command [{Command}]: conflict within the same connection. " +
                "This typically indicates a statement is still open on the same connection while " +
                "a write is attempted. Extended error code: {ExtendedCode}.",
                TruncateCommand(commandText),
                sqlEx.SqliteExtendedErrorCode);
        }
    }

    private void UpgradeToBeginImmediate(DbCommand command)
    {
        if (!_options.UpgradeTransactionsToImmediate) return;
        if (!TryRewriteDeferredBegin(command.CommandText, out var rewritten)) return;

        var original = command.CommandText;
        command.CommandText = rewritten;
        _logger?.LogDebug(
            "Upgraded [{Original}] to BEGIN IMMEDIATE to prevent SQLITE_BUSY_SNAPSHOT " +
            "mid-transaction. Set UpgradeTransactionsToImmediate = false to disable.",
            original);
    }

    /// <summary>
    /// Rewrites a command that is only a deferred SQLite transaction start.
    /// Returns <see langword="false"/> for every other statement, including batches,
    /// comments, trigger bodies, savepoints, and BEGIN IMMEDIATE / EXCLUSIVE.
    /// </summary>
    internal static bool TryRewriteDeferredBegin(string? commandText, out string rewritten)
    {
        rewritten = commandText ?? string.Empty;
        if (string.IsNullOrWhiteSpace(commandText))
            return false;

        var text = commandText.Trim();

        // Comments can hide a real statement or mention BEGIN in passing.
        // Leave them untouched rather than guess which tokens are executable.
        if (text.Contains("--", StringComparison.Ordinal) ||
            text.Contains("/*", StringComparison.Ordinal) ||
            text.Contains("*/", StringComparison.Ordinal))
            return false;

        if (!text.StartsWith("BEGIN", StringComparison.OrdinalIgnoreCase))
            return false;

        // Already a reserved or exclusive write transaction.
        if (text.IndexOf("IMMEDIATE", StringComparison.OrdinalIgnoreCase) >= 0 ||
            text.IndexOf("EXCLUSIVE", StringComparison.OrdinalIgnoreCase) >= 0)
            return false;

        // One trailing terminator only. A semicolon anywhere else means this command
        // is a batch (BEGIN plus more SQL). Replacing the whole batch would drop that SQL.
        if (text.EndsWith(';'))
            text = text.Substring(0, text.Length - 1).TrimEnd();
        if (text.IndexOf(';') >= 0)
            return false;

        var collapsed = System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ").Trim();
        if (!collapsed.Equals("BEGIN", StringComparison.OrdinalIgnoreCase) &&
            !collapsed.Equals("BEGIN TRANSACTION", StringComparison.OrdinalIgnoreCase) &&
            !collapsed.Equals("BEGIN DEFERRED", StringComparison.OrdinalIgnoreCase) &&
            !collapsed.Equals("BEGIN DEFERRED TRANSACTION", StringComparison.OrdinalIgnoreCase))
            return false;

        rewritten = "BEGIN IMMEDIATE";
        return true;
    }

    private static string TruncateCommand(string commandText)
        => commandText.Length <= 120 ? commandText : commandText[..120] + "…";

    // --- Transaction Interception ---

    /// <inheritdoc />
    public InterceptionResult<DbTransaction> TransactionStarting(
        DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result)
    {
        return result;
    }

    /// <inheritdoc />
    public ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
        DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result, CancellationToken cancellationToken = default)
    {
        return new(result);
    }

    /// <inheritdoc />
    public DbTransaction TransactionStarted(DbConnection connection, TransactionEndEventData eventData, DbTransaction result) => result;
    /// <inheritdoc />
    public ValueTask<DbTransaction> TransactionStartedAsync(DbConnection connection, TransactionEndEventData eventData, DbTransaction result, CancellationToken cancellationToken = default) => new(result);
    /// <inheritdoc />
    public InterceptionResult TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData, InterceptionResult result) => result;
    /// <inheritdoc />
    public ValueTask<InterceptionResult> TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) => new(result);
    /// <inheritdoc />
    public InterceptionResult TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData, InterceptionResult result) => result;
    /// <inheritdoc />
    public ValueTask<InterceptionResult> TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) => new(result);
    /// <inheritdoc />
    public InterceptionResult CreatingSavepoint(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result) => result;
    /// <inheritdoc />
    public ValueTask<InterceptionResult> CreatingSavepointAsync(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) => new(result);
    /// <inheritdoc />
    public void CreatedSavepoint(DbTransaction transaction, TransactionEventData eventData) { }
    /// <inheritdoc />
    public Task CreatedSavepointAsync(DbTransaction transaction, TransactionEventData eventData, CancellationToken cancellationToken = default) => Task.CompletedTask;
    /// <inheritdoc />
    public InterceptionResult RollingBackToSavepoint(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result) => result;
    /// <inheritdoc />
    public ValueTask<InterceptionResult> RollingBackToSavepointAsync(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) => new(result);
    /// <inheritdoc />
    public void RolledBackToSavepoint(DbTransaction transaction, TransactionEventData eventData) { }
    /// <inheritdoc />
    public Task RolledBackToSavepointAsync(DbTransaction transaction, TransactionEventData eventData, CancellationToken cancellationToken = default) => Task.CompletedTask;
    /// <inheritdoc />
    public InterceptionResult ReleasingSavepoint(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result) => result;
    /// <inheritdoc />
    public ValueTask<InterceptionResult> ReleasingSavepointAsync(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) => new(result);
    /// <inheritdoc />
    public void ReleasedSavepoint(DbTransaction transaction, TransactionEventData eventData) { }
    /// <inheritdoc />
    public Task ReleasedSavepointAsync(DbTransaction transaction, TransactionEventData eventData, CancellationToken cancellationToken = default) => Task.CompletedTask;
    /// <inheritdoc />
    public InterceptionResult TransactionExplictlyStarted(DbConnection connection, TransactionEndEventData eventData, InterceptionResult result) => result;
    /// <inheritdoc />
    public ValueTask<InterceptionResult> TransactionExplictlyStartedAsync(DbConnection connection, TransactionEndEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) => new(result);

    // --- Connection Management (IConnectionInterceptor) ---
    /// <inheritdoc />
    public void ConnectionOpening(DbConnection connection, ConnectionEventData eventData)
    {
        SqliteConnectionEnhancer.PrepareForConnectionOpen(connection);
    }
    /// <inheritdoc />
    public Task ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData, CancellationToken cancellationToken = default)
    {
        SqliteConnectionEnhancer.PrepareForConnectionOpen(connection);
        return Task.CompletedTask;
    }
    /// <inheritdoc />
    public void ConnectionClosed(DbConnection connection, ConnectionEndEventData eventData) { }
    /// <inheritdoc />
    public Task ConnectionClosedAsync(DbConnection connection, ConnectionEndEventData eventData) => Task.CompletedTask;
    /// <inheritdoc />
    public void ConnectionClosing(DbConnection connection, ConnectionEventData eventData) { }
    /// <inheritdoc />
    public Task ConnectionClosingAsync(DbConnection connection, ConnectionEventData eventData) => Task.CompletedTask;
    /// <inheritdoc />
    public void ConnectionFailed(DbConnection connection, ConnectionErrorEventData eventData) { }
    /// <inheritdoc />
    public Task ConnectionFailedAsync(DbConnection connection, ConnectionErrorEventData eventData) => Task.CompletedTask;
}
