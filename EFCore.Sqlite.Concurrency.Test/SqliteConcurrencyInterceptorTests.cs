using System.Data.Common;
using EntityFrameworkCore.Sqlite.Concurrency;
using EntityFrameworkCore.Sqlite.Concurrency.Models;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace EFCore.Sqlite.Concurrency.Test;

public class SqliteConcurrencyInterceptorTests
{
    [Theory]
    [InlineData("BEGIN")]
    [InlineData("begin")]
    [InlineData("BEGIN TRANSACTION")]
    [InlineData("BEGIN TRANSACTION;")]
    [InlineData("BEGIN DEFERRED")]
    [InlineData("BEGIN DEFERRED;")]
    [InlineData("BEGIN DEFERRED TRANSACTION")]
    [InlineData("  BEGIN TRANSACTION ;  ")]
    public async Task RewritesDeferredBeginStatements(string sql)
    {
        var interceptor = new SqliteConcurrencyInterceptor(new SqliteConcurrencyOptions(), ConnectionStrings.Unique());
        var command = new SqliteCommand(sql);

        interceptor.NonQueryExecuting(command, default!, default);
        Assert.Equal("BEGIN IMMEDIATE", command.CommandText);

        command.CommandText = sql;
        await interceptor.NonQueryExecutingAsync(command, default!, default);
        Assert.Equal("BEGIN IMMEDIATE", command.CommandText);

        command.CommandText = sql;
        interceptor.ReaderExecuting(command, default!, default);
        Assert.Equal("BEGIN IMMEDIATE", command.CommandText);

        command.CommandText = sql;
        interceptor.ScalarExecuting(command, default!, default);
        Assert.Equal("BEGIN IMMEDIATE", command.CommandText);
    }

    [Theory]
    [InlineData("BEGIN IMMEDIATE")]
    [InlineData("BEGIN IMMEDIATE;")]
    [InlineData("BEGIN EXCLUSIVE")]
    [InlineData("BEGIN EXCLUSIVE TRANSACTION;")]
    [InlineData("SELECT 1")]
    [InlineData("BEGIN TRANSACTION; SELECT 1")]
    public void LeavesNonDeferredStatementsAlone(string sql)
    {
        var interceptor = new SqliteConcurrencyInterceptor(new SqliteConcurrencyOptions(), ConnectionStrings.Unique());
        var command = new SqliteCommand(sql);

        interceptor.NonQueryExecuting(command, default!, default);

        Assert.Equal(sql, command.CommandText);
    }

    [Fact]
    public void UpgradeCanBeDisabled()
    {
        var interceptor = new SqliteConcurrencyInterceptor(
            new SqliteConcurrencyOptions { UpgradeTransactionsToImmediate = false },
            ConnectionStrings.Unique());
        var command = new SqliteCommand("BEGIN TRANSACTION;");

        interceptor.NonQueryExecuting(command, default!, default);

        Assert.Equal("BEGIN TRANSACTION;", command.CommandText);
    }

    [Fact]
    public async Task ExecuteSql_BeginTransaction_TakesTheWriteLockWhenUpgradeIsEnabled()
    {
        var connectionString = ConnectionStrings.Unique();
        await using var holder = new UpgradeContext(connectionString, upgrade: true);
        await using var contender = new UpgradeContext(connectionString, upgrade: true);
        await holder.Database.OpenConnectionAsync();
        await contender.Database.OpenConnectionAsync();

        await holder.Database.ExecuteSqlRawAsync("BEGIN TRANSACTION;");
        try
        {
            // The holder was upgraded to BEGIN IMMEDIATE, so it owns the reserved lock.
            // The contender's BEGIN IMMEDIATE then fails with SQLITE_BUSY. The provider
            // retries until CommandTimeout (1 second) before surfacing that error.
            var ex = await Assert.ThrowsAsync<SqliteException>(() =>
                contender.Database.ExecuteSqlRawAsync("BEGIN IMMEDIATE;"));
            Assert.Equal(5, ex.SqliteErrorCode);
        }
        finally
        {
            await holder.Database.ExecuteSqlRawAsync("ROLLBACK;");
        }
    }

    [Fact]
    public async Task ExecuteSql_BeginTransaction_DoesNotTakeTheWriteLockWhenUpgradeIsDisabled()
    {
        var connectionString = ConnectionStrings.Unique();
        await using var holder = new UpgradeContext(connectionString, upgrade: false);
        await using var contender = new UpgradeContext(connectionString, upgrade: false);
        await holder.Database.OpenConnectionAsync();
        await contender.Database.OpenConnectionAsync();

        await holder.Database.ExecuteSqlRawAsync("BEGIN TRANSACTION;");
        try
        {
            await contender.Database.ExecuteSqlRawAsync("BEGIN IMMEDIATE;");
            await contender.Database.ExecuteSqlRawAsync("ROLLBACK;");
        }
        finally
        {
            await holder.Database.ExecuteSqlRawAsync("ROLLBACK;");
        }
    }

    [Fact]
    public async Task ConnectionOpen_AppliesWalBusyTimeoutAndSynchronous()
    {
        var connectionString = ConnectionStrings.Unique();
        var options = new DbContextOptionsBuilder<PragmaContext>()
            .UseSqliteWithConcurrency(connectionString, configure =>
            {
                configure.BusyTimeout = TimeSpan.FromSeconds(5);
                configure.SynchronousMode = SqliteSynchronousMode.Full;
                configure.WalAutoCheckpoint = 50;
            })
            .Options;

        await using var context = new PragmaContext(options);
        await context.Database.OpenConnectionAsync();
        try
        {
            var connection = context.Database.GetDbConnection();
            Assert.Equal("wal", await ReadPragmaAsync(connection, "PRAGMA journal_mode;"));
            Assert.Equal("5000", await ReadPragmaAsync(connection, "PRAGMA busy_timeout;"));
            Assert.Equal("2", await ReadPragmaAsync(connection, "PRAGMA synchronous;"));
            Assert.Equal("50", await ReadPragmaAsync(connection, "PRAGMA wal_autocheckpoint;"));
        }
        finally
        {
            await context.Database.CloseConnectionAsync();
        }
    }

    private static async Task<string> ReadPragmaAsync(DbConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var value = await command.ExecuteScalarAsync();
        return Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "";
    }

    private sealed class UpgradeContext : DbContext
    {
        private readonly string _connectionString;
        private readonly bool _upgrade;

        public UpgradeContext(string connectionString, bool upgrade)
        {
            _connectionString = connectionString;
            _upgrade = upgrade;
        }

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            optionsBuilder.UseSqliteWithConcurrency(_connectionString, options =>
            {
                options.UpgradeTransactionsToImmediate = _upgrade;
                options.BusyTimeout = TimeSpan.Zero;
                // Microsoft.Data.Sqlite retries SQLITE_BUSY until CommandTimeout (seconds).
                // 1 is the smallest value that still fails the locked BEGIN instead of waiting
                // out the 300s library default. The lock is held for the whole call, so the
                // failure is deterministic.
                options.CommandTimeout = 1;
            });
        }
    }

    private sealed class PragmaContext : DbContext
    {
        public PragmaContext(DbContextOptions options) : base(options) { }
    }

}
