using EntityFrameworkCore.Sqlite.Concurrency;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace EFCore.Sqlite.Concurrency.Test;

public class ConnectionStringTests
{
    [Theory]
    [InlineData("Data Source=app.db;Cache=Shared")]
    [InlineData("Data Source=app.db;Cache=Shared;")]
    [InlineData("cache=shared;Data Source=app.db")]
    public void GetOptimizedConnectionString_RejectsSharedCache(string connectionString)
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            SqliteConnectionEnhancer.GetOptimizedConnectionString(connectionString));

        Assert.Contains("Cache=Shared", ex.Message);
        Assert.Equal("originalConnectionString", ex.ParamName);
    }

    [Fact]
    public void UseSqliteWithConcurrency_RejectsSharedCache()
    {
        var builder = new DbContextOptionsBuilder();

        var ex = Assert.Throws<ArgumentException>(() =>
            builder.UseSqliteWithConcurrency("Data Source=app.db;Cache=Shared"));

        Assert.Contains("Cache=Shared", ex.Message);
    }

    [Fact]
    public void GetOptimizedConnectionString_EnablesPoolingAndReadWriteCreate()
    {
        var optimized = SqliteConnectionEnhancer.GetOptimizedConnectionString(ConnectionStrings.Unique());
        var builder = new SqliteConnectionStringBuilder(optimized);

        Assert.NotEqual(SqliteCacheMode.Shared, builder.Cache);
        Assert.True(builder.Pooling);
        Assert.True(builder.ForeignKeys);
        Assert.Equal(SqliteOpenMode.ReadWriteCreate, builder.Mode);
    }
}
