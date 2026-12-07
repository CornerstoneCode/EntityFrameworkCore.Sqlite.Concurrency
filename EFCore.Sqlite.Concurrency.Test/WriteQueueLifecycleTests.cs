using EntityFrameworkCore.Sqlite.Concurrency;

namespace EFCore.Sqlite.Concurrency.Test;

public class WriteQueueLifecycleTests
{
    [Fact]
    public async Task EnqueueAsync_PropagatesWorkExceptions()
    {
        var queue = new SqliteWriteQueue(null);
        try
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                queue.EnqueueAsync<int>(() => throw new InvalidOperationException("boom")));
            Assert.Equal("boom", ex.Message);
        }
        finally
        {
            await queue.DisposeAsync();
            await queue.DisposeAsync();
        }
    }

    [Fact]
    public async Task EnqueueAsync_CancellationDoesNotDeadlockTheWriter()
    {
        var queue = new SqliteWriteQueue(null);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var running = queue.EnqueueAsync(async () =>
        {
            started.TrySetResult();
            await release.Task;
            return 1;
        });
        await started.Task;

        using var cts = new CancellationTokenSource();
        var waiting = queue.EnqueueAsync(async () => 2, cts.Token);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);

        release.TrySetResult();
        Assert.Equal(1, await running);
        await queue.DisposeAsync();
    }

    [Fact]
    public async Task DisposeAsync_DrainsQueuedWorkThenBecomesIdempotent()
    {
        var queue = new SqliteWriteQueue(null);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var running = queue.EnqueueAsync(async () =>
        {
            started.TrySetResult();
            await release.Task;
            return 1;
        });
        await started.Task;

        var pending = queue.EnqueueAsync(() => Task.FromResult(5));
        release.TrySetResult();
        await queue.DisposeAsync();

        Assert.Equal(1, await running);
        Assert.Equal(5, await pending);
        await queue.DisposeAsync();
    }

    [Fact]
    public async Task SyncOverAsync_DoesNotDeadlock()
    {
        var queue = new SqliteWriteQueue(null);
        try
        {
            var work = queue.EnqueueAsync(async () =>
            {
                await Task.Yield();
                return 7;
            });

            var finished = await Task.WhenAny(work, Task.Delay(TimeSpan.FromSeconds(5)));
            Assert.Same(work, finished);
            Assert.Equal(7, await work);
        }
        finally
        {
            await queue.DisposeAsync();
        }
    }

    [Fact]
    public async Task Requests_RunInFifoOrder()
    {
        var queue = new SqliteWriteQueue(null);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<int>();

        var first = queue.EnqueueAsync(async () =>
        {
            await gate.Task;
            order.Add(1);
            return 1;
        });
        var second = queue.EnqueueAsync(() =>
        {
            order.Add(2);
            return Task.FromResult(2);
        });
        var third = queue.EnqueueAsync(() =>
        {
            order.Add(3);
            return Task.FromResult(3);
        });

        gate.TrySetResult();
        Assert.Equal(1, await first);
        Assert.Equal(2, await second);
        Assert.Equal(3, await third);
        Assert.Equal(new[] { 1, 2, 3 }, order);
        await queue.DisposeAsync();
    }
}
