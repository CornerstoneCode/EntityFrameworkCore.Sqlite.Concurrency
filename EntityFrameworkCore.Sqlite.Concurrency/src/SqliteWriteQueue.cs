using System.Threading.Channels;

namespace EntityFrameworkCore.Sqlite.Concurrency;

internal sealed class SqliteWriteQueue : IAsyncDisposable
{
    private readonly Channel<IWriteRequest> _channel;
    private readonly Task _writerTask;
    private int _disposed;

    internal SqliteWriteQueue(int? capacity)
    {
        _channel = capacity.HasValue
            ? Channel.CreateBounded<IWriteRequest>(new BoundedChannelOptions(capacity.Value)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = false
            })
            : Channel.CreateUnbounded<IWriteRequest>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false
            });

        _writerTask = Task.Run(RunAsync);
    }

    /// <summary>
    /// Number of requests sitting in the channel, not including the one the writer is executing.
    /// Unbounded channels do not report a count; this returns <see langword="null"/> in that case.
    /// </summary>
    internal int? PendingCount => _channel.Reader.CanCount ? _channel.Reader.Count : null;

    /// <summary>
    /// Attempts to queue <paramref name="request"/> without waiting.
    /// Returns <see langword="false"/> when a bounded channel is at capacity.
    /// </summary>
    internal bool TryEnqueue(IWriteRequest request) => _channel.Writer.TryWrite(request);

    /// <summary>
    /// Completes when the channel will accept another request.
    /// Already completed when the channel has spare capacity.
    /// </summary>
    internal ValueTask<bool> WaitForSpaceAsync(CancellationToken cancellationToken = default)
        => _channel.Writer.WaitToWriteAsync(cancellationToken);

    /// <summary>
    /// Queues <paramref name="work"/> and returns once it has been accepted by the channel,
    /// before the background writer executes it.
    /// </summary>
    internal async Task<WriteRequest<T>> EnqueuePendingAsync<T>(Func<Task<T>> work, CancellationToken cancellationToken = default)
    {
        var request = new WriteRequest<T>(work);
        await _channel.Writer.WriteAsync(request, cancellationToken).ConfigureAwait(false);
        return request;
    }

    internal async Task<T> EnqueueAsync<T>(Func<Task<T>> work, CancellationToken ct = default)
    {
        // Reentrancy: already inside the writer loop — execute directly so a nested
        // write cannot deadlock behind the request that is running it.
        // AsyncLocal flows to child tasks started from this call. Those children also
        // skip the queue. Await nested writes; do not hop to Task.Run and then write.
        if (SqliteConnectionEnhancer.IsWriteLockHeld.Value)
            return await work().ConfigureAwait(false);

        var request = new WriteRequest<T>(work);
        await _channel.Writer.WriteAsync(request, ct).ConfigureAwait(false);

        // The work is already queued. Cancelling the waiter must not leave a faulted
        // completion unobserved, and must not try to pull the request back out (that
        // would reorder or drop a write another caller is counting on).
        return await AwaitCompletionAsync(request.Completion.Task, ct).ConfigureAwait(false);
    }

    private async Task RunAsync()
    {
        try
        {
#if NETSTANDARD2_0
            while (await _channel.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (_channel.Reader.TryRead(out var req))
                    await ExecuteRequestAsync(req).ConfigureAwait(false);
            }
#else
            await foreach (var request in _channel.Reader.ReadAllAsync().ConfigureAwait(false))
                await ExecuteRequestAsync(request).ConfigureAwait(false);
#endif
        }
        catch (Exception ex)
        {
            // A failed writer loop must not leave queued callers blocked forever.
            _channel.Writer.TryComplete(ex);
        }
    }

    private static async Task ExecuteRequestAsync(IWriteRequest request)
    {
        SqliteConnectionEnhancer.IsWriteLockHeld.Value = true;
        try
        {
            await request.ExecuteAsync().ConfigureAwait(false);
        }
        finally
        {
            SqliteConnectionEnhancer.IsWriteLockHeld.Value = false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        // TryComplete lets already-queued requests drain. A second dispose is a no-op.
        _channel.Writer.TryComplete();
        await _writerTask.ConfigureAwait(false);
    }

    private static async Task<T> AwaitCompletionAsync<T>(Task<T> completion, CancellationToken cancellationToken)
    {
        if (!cancellationToken.CanBeCanceled)
            return await completion.ConfigureAwait(false);

#if !NETSTANDARD2_0
        try
        {
            return await completion.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            ObserveFault(completion);
            throw;
        }
#else
        var cancel = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (cancellationToken.Register(
            static state => ((TaskCompletionSource<bool>)state!).TrySetResult(true),
            cancel))
        {
            var finished = await Task.WhenAny(completion, cancel.Task).ConfigureAwait(false);
            if (finished != completion)
            {
                ObserveFault(completion);
                throw new OperationCanceledException(cancellationToken);
            }

            return await completion.ConfigureAwait(false);
        }
#endif
    }

    private static void ObserveFault(Task task)
    {
        if (task.IsCompleted)
        {
            _ = task.Exception;
            return;
        }

        _ = task.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}

internal interface IWriteRequest
{
    Task ExecuteAsync();
}

internal sealed class WriteRequest<T> : IWriteRequest
{
    private readonly Func<Task<T>> _work;
    internal readonly TaskCompletionSource<T> Completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal WriteRequest(Func<Task<T>> work) => _work = work;

    public async Task ExecuteAsync()
    {
        try
        {
            var result = await _work().ConfigureAwait(false);
            Completion.TrySetResult(result);
        }
        catch (Exception ex)
        {
            Completion.TrySetException(ex);
        }
    }
}
