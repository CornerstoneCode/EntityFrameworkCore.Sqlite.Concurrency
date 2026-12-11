using EntityFrameworkCore.Sqlite.Concurrency;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace EFCore.Sqlite.Concurrency.Test;

/// <summary>
/// Retry classification and restart behavior. Backoff is real but capped at one wait
/// (maxRetries: 1) so the tests stay short and do not depend on timing windows.
/// </summary>
public class RetryBehaviorTests
{
    [Fact]
    public void ErrorClassification_SeparatesSnapshotFromRetryableBusyAndLocked()
    {
        var busy = new SqliteException("busy", SqliteErrorCodes.Busy, SqliteErrorCodes.Busy);
        var timeout = new SqliteException("timeout", SqliteErrorCodes.Busy, SqliteErrorCodes.BusyTimeout);
        var recovery = new SqliteException("recovery", SqliteErrorCodes.Busy, SqliteErrorCodes.BusyRecovery);
        var snapshot = new SqliteException("snapshot", SqliteErrorCodes.Busy, SqliteErrorCodes.BusySnapshot);
        var locked = new SqliteException("locked", SqliteErrorCodes.Locked, SqliteErrorCodes.Locked);

        Assert.True(SqliteErrorCodes.IsRetryableBusy(busy));
        Assert.True(SqliteErrorCodes.IsRetryableBusy(timeout));
        Assert.True(SqliteErrorCodes.IsRetryableBusy(recovery));
        Assert.False(SqliteErrorCodes.IsBusySnapshot(busy));

        Assert.False(SqliteErrorCodes.IsRetryableBusy(snapshot));
        Assert.True(SqliteErrorCodes.IsAnyBusy(snapshot));
        Assert.True(SqliteErrorCodes.IsBusySnapshot(snapshot));

        Assert.False(SqliteErrorCodes.IsAnyBusy(locked));
        Assert.True(SqliteErrorCodes.IsLocked(locked));
        Assert.False(SqliteErrorCodes.IsRetryableBusy(locked));
    }

    [Fact]
    public async Task ExecuteWithRetryAsync_RetriesBusyAndRestartsTheWholeOperation()
    {
        await using var context = new ProbeContext(ConnectionStrings.Unique());
        var calls = 0;

        var result = await context.ExecuteWithRetryAsync(_ =>
        {
            calls++;
            if (calls == 1)
                throw Busy(SqliteErrorCodes.Busy);
            return Task.FromResult(42);
        }, maxRetries: 1);

        Assert.Equal(42, result);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task ExecuteWithRetryAsync_RestartsWholeOperationOnBusySnapshot()
    {
        await using var context = new ProbeContext(ConnectionStrings.Unique());
        var calls = 0;

        var result = await context.ExecuteWithRetryAsync(_ =>
        {
            calls++;
            if (calls == 1)
                throw Busy(SqliteErrorCodes.BusySnapshot);
            return Task.FromResult("fresh-snapshot");
        }, maxRetries: 1);

        Assert.Equal("fresh-snapshot", result);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task ExecuteWithRetryAsync_HonorsCancellationBeforeTheFirstAttempt()
    {
        await using var context = new ProbeContext(ConnectionStrings.Unique());
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var calls = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            context.ExecuteWithRetryAsync(_ =>
            {
                calls++;
                return Task.FromResult(1);
            }, cancellationToken: cts.Token));

        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task ExecuteWithRetryAsync_DoesNotRetryLockedOrUnrelatedExceptions()
    {
        await using var context = new ProbeContext(ConnectionStrings.Unique());

        var lockedCalls = 0;
        await Assert.ThrowsAsync<SqliteException>(() => context.ExecuteWithRetryAsync<int>(_ =>
        {
            lockedCalls++;
            throw new SqliteException("locked", SqliteErrorCodes.Locked, SqliteErrorCodes.Locked);
        }, maxRetries: 5));
        Assert.Equal(1, lockedCalls);

        var otherCalls = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => context.ExecuteWithRetryAsync<int>(_ =>
        {
            otherCalls++;
            throw new InvalidOperationException("not a sqlite busy error");
        }, maxRetries: 5));
        Assert.Equal(1, otherCalls);
    }

    [Fact]
    public async Task ExecuteWithRetryAsync_PropagatesBusyAfterRetriesAreExhausted()
    {
        await using var context = new ProbeContext(ConnectionStrings.Unique());
        var calls = 0;

        var ex = await Assert.ThrowsAsync<SqliteException>(() => context.ExecuteWithRetryAsync<int>(_ =>
        {
            calls++;
            throw Busy(SqliteErrorCodes.BusySnapshot);
        }, maxRetries: 1));

        Assert.Equal(SqliteErrorCodes.BusySnapshot, ex.SqliteExtendedErrorCode);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task SaveChangesSerializedAsync_RetriesBusyIncludingDbUpdateException()
    {
        await using var context = new ProbeContext(ConnectionStrings.Unique());
        var calls = 0;

        var saved = await context.SaveChangesSerializedAsync(_ =>
        {
            calls++;
            if (calls == 1)
                throw new DbUpdateException("wrapped", Busy(SqliteErrorCodes.Busy));
            return Task.FromResult(7);
        }, maxRetries: 2);

        Assert.Equal(7, saved);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task SaveChangesSerializedAsync_DoesNotRetryBusySnapshot()
    {
        await using var context = new ProbeContext(ConnectionStrings.Unique());
        var calls = 0;

        var ex = await Assert.ThrowsAsync<SqliteException>(() => context.SaveChangesSerializedAsync(_ =>
        {
            calls++;
            throw Busy(SqliteErrorCodes.BusySnapshot);
        }, maxRetries: 5));

        Assert.Equal(SqliteErrorCodes.BusySnapshot, ex.SqliteExtendedErrorCode);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ExecuteWriteAsync_RetriesBusyWrappedInDbUpdateException()
    {
        await using var context = new ThreadSafeSqliteStressContext(ConnectionStrings.Unique());
        await context.Database.EnsureCreatedAsync();
        var calls = 0;

        var result = await context.ExecuteWriteAsync<int>(_ =>
        {
            calls++;
            if (calls < 3)
                throw new DbUpdateException("wrapped", Busy(SqliteErrorCodes.Busy));
            return Task.FromResult(9);
        });

        Assert.Equal(9, result);
        Assert.Equal(3, calls);
    }

    private static SqliteException Busy(int extendedErrorCode)
        => new("busy", SqliteErrorCodes.Busy, extendedErrorCode);

    private sealed class ProbeContext : DbContext
    {
        private readonly string _connectionString;

        public ProbeContext(string connectionString) => _connectionString = connectionString;

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
            => optionsBuilder.UseSqliteWithConcurrency(_connectionString);
    }
}
