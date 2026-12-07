using EntityFrameworkCore.Sqlite.Concurrency;
using EntityFrameworkCore.Sqlite.Concurrency.Models;

namespace EFCore.Sqlite.Concurrency.Test;

public class WriteQueueCapacityTests
{
    [Fact]
    public async Task BoundedCapacity_HoldsOnePendingRequestAndRejectsTheNextUntilSpaceFrees()
    {
        var queue = new SqliteWriteQueue(1);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            var running = queue.EnqueueAsync(async () =>
            {
                started.TrySetResult();
                await release.Task;
                return 1;
            });
            await started.Task;

            var pending = await queue.EnqueuePendingAsync(async () => 2);
            Assert.Equal(1, queue.PendingCount);
            Assert.False(queue.TryEnqueue(new WriteRequest<int>(() => Task.FromResult(3))));

            var space = queue.WaitForSpaceAsync();
            Assert.False(space.IsCompleted);

            release.TrySetResult();
            Assert.Equal(1, await running);
            Assert.Equal(2, await pending.Completion.Task);
            Assert.True(await space);
            Assert.Equal(0, queue.PendingCount);
        }
        finally
        {
            release.TrySetResult();
            await queue.DisposeAsync();
        }
    }

    [Fact]
    public async Task UnboundedCapacity_AcceptsMultiplePendingRequestsInFifoOrder()
    {
        var queue = new SqliteWriteQueue(null);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<int>();

        try
        {
            var running = queue.EnqueueAsync(async () =>
            {
                started.TrySetResult();
                await release.Task;
                order.Add(1);
                return 1;
            });
            await started.Task;

            var second = await queue.EnqueuePendingAsync(() =>
            {
                order.Add(2);
                return Task.FromResult(2);
            });
            var third = await queue.EnqueuePendingAsync(() =>
            {
                order.Add(3);
                return Task.FromResult(3);
            });

            Assert.False(second.Completion.Task.IsCompleted);
            Assert.False(third.Completion.Task.IsCompleted);

            release.TrySetResult();
            await running;
            Assert.Equal(2, await second.Completion.Task);
            Assert.Equal(3, await third.Completion.Task);
            Assert.Equal(new[] { 1, 2, 3 }, order);
        }
        finally
        {
            release.TrySetResult();
            await queue.DisposeAsync();
        }
    }

    [Fact]
    public async Task Interceptor_UsesWriteQueueCapacityOnlyWhenTheQueueIsFirstCreated()
    {
        var connectionString = ConnectionStrings.Unique();
        _ = new SqliteConcurrencyInterceptor(
            new SqliteConcurrencyOptions { WriteQueueCapacity = 1 },
            connectionString);

        var queue = SqliteConnectionEnhancer.GetWriteQueue(connectionString, capacity: 100);
        Assert.Same(queue, SqliteConnectionEnhancer.GetWriteQueue(connectionString));

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = queue.EnqueueAsync(async () =>
        {
            started.TrySetResult();
            await release.Task;
            return 0;
        });

        try
        {
            await started.Task;
            await queue.EnqueuePendingAsync(() => Task.FromResult(0));
            Assert.Equal(1, queue.PendingCount);
            Assert.False(queue.TryEnqueue(new WriteRequest<int>(() => Task.FromResult(0))));
        }
        finally
        {
            release.TrySetResult();
            await running;
        }
    }
}
