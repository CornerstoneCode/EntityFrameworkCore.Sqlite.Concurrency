using EntityFrameworkCore.Sqlite.Concurrency;
using Microsoft.EntityFrameworkCore;

namespace EFCore.Sqlite.Concurrency.Test;

/// <summary>
/// Repeated mixed read/write rounds against one database. Included in CI; each round is small.
/// </summary>
public class MixedWorkloadSoakTests
{
    [Fact]
    public async Task RepeatedRounds_NoLostRowsOrReadFailures()
    {
        const int rounds = 8;
        const int writers = 24;
        const int readers = 24;
        const int rowsPerWriter = 10;

        using var db = new TempDatabase();
        var expected = 0;

        for (var round = 0; round < rounds; round++)
        {
            var writerTasks = Enumerable.Range(0, writers).Select(async writerIdx =>
            {
                await using var ctx = db.CreateContext();
                var entities = Enumerable.Range(0, rowsPerWriter)
                    .Select(i => new StressEntity
                    {
                        Id = Guid.NewGuid(),
                        WriterIndex = writerIdx,
                        Payload = $"soak-r{round}-w{writerIdx}-{i}"
                    })
                    .ToList();
                ctx.Entities.AddRange(entities);
                await ctx.SaveChangesSerializedAsync();
            });

            var readerTasks = Enumerable.Range(0, readers).Select(async _ =>
            {
                await using var ctx = db.CreateContext();
                var count = await ctx.Entities.CountAsync();
                Assert.True(count >= 0);
            });

            await Task.WhenAll(writerTasks.Concat(readerTasks));
            expected += writers * rowsPerWriter;
        }

        await using var verify = db.CreateContext();
        var all = await verify.Entities.ToListAsync();
        Assert.Equal(expected, all.Count);
        Assert.Equal(expected, all.Select(e => e.Id).Distinct().Count());
    }
}
