using EntityFrameworkCore.Sqlite.Concurrency;
using EntityFrameworkCore.Sqlite.Concurrency.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace EFCore.Sqlite.Concurrency.Test;

public class SqliteConcurrencyOptionsTests
{
    [Fact]
    public void Validate_AcceptsBoundaryValues()
    {
        var options = new SqliteConcurrencyOptions
        {
            MaxRetryAttempts = 1,
            BusyTimeout = TimeSpan.Zero,
            CommandTimeout = 0,
            WalAutoCheckpoint = 0,
            WriteQueueCapacity = null
        };

        options.Validate();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Validate_RejectsNonPositiveMaxRetryAttempts(int attempts)
    {
        var options = new SqliteConcurrencyOptions { MaxRetryAttempts = attempts };

        var ex = Assert.Throws<ArgumentOutOfRangeException>(() => options.Validate());

        Assert.Equal(nameof(SqliteConcurrencyOptions.MaxRetryAttempts), ex.ParamName);
    }

    [Fact]
    public void Validate_RejectsNegativeBusyTimeout()
    {
        var options = new SqliteConcurrencyOptions { BusyTimeout = TimeSpan.FromMilliseconds(-1) };

        var ex = Assert.Throws<ArgumentOutOfRangeException>(() => options.Validate());

        Assert.Equal(nameof(SqliteConcurrencyOptions.BusyTimeout), ex.ParamName);
    }

    [Fact]
    public void Validate_RejectsNegativeCommandTimeout()
    {
        var options = new SqliteConcurrencyOptions { CommandTimeout = -1 };

        var ex = Assert.Throws<ArgumentOutOfRangeException>(() => options.Validate());

        Assert.Equal(nameof(SqliteConcurrencyOptions.CommandTimeout), ex.ParamName);
    }

    [Fact]
    public void Validate_RejectsNegativeWalAutoCheckpoint()
    {
        var options = new SqliteConcurrencyOptions { WalAutoCheckpoint = -1 };

        var ex = Assert.Throws<ArgumentOutOfRangeException>(() => options.Validate());

        Assert.Equal(nameof(SqliteConcurrencyOptions.WalAutoCheckpoint), ex.ParamName);
    }

    [Fact]
    public void UseSqliteWithConcurrency_ValidatesOptionsBeforeOpening()
    {
        var builder = new DbContextOptionsBuilder();

        var ex = Assert.Throws<ArgumentOutOfRangeException>(() =>
            builder.UseSqliteWithConcurrency(
                ConnectionStrings.Unique(),
                options => options.MaxRetryAttempts = 0));

        Assert.Equal(nameof(SqliteConcurrencyOptions.MaxRetryAttempts), ex.ParamName);
    }

    [Fact]
    public void Equals_IgnoresLoggerFactory()
    {
        var left = new SqliteConcurrencyOptions();
        var right = new SqliteConcurrencyOptions { LoggerFactory = NullLoggerFactory.Instance };

        Assert.True(left.Equals(right));
        Assert.Equal(left.GetHashCode(), right.GetHashCode());
    }

    [Fact]
    public void Equals_DetectsBehavioralDifferences()
    {
        var left = new SqliteConcurrencyOptions();
        var right = new SqliteConcurrencyOptions { WriteQueueCapacity = 4 };

        Assert.False(left.Equals(right));
    }

    [Fact]
    public void GetInterceptor_RejectsMismatchedOptions_AndAllowsLoggerFactoryDrift()
    {
        var connectionString = SqliteConnectionEnhancer.GetOptimizedConnectionString(ConnectionStrings.Unique());
        var first = SqliteConnectionEnhancer.GetInterceptor(connectionString, new SqliteConcurrencyOptions());

        var same = SqliteConnectionEnhancer.GetInterceptor(
            connectionString,
            new SqliteConcurrencyOptions { LoggerFactory = NullLoggerFactory.Instance });

        Assert.Same(first, same);

        var ex = Assert.Throws<ArgumentException>(() =>
            SqliteConnectionEnhancer.GetInterceptor(
                connectionString,
                new SqliteConcurrencyOptions { BusyTimeout = TimeSpan.FromSeconds(1) }));

        Assert.Equal("options", ex.ParamName);
    }
}
