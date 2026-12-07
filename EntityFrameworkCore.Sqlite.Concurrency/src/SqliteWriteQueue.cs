using System.Threading.Channels;

namespace EntityFrameworkCore.Sqlite.Concurrency;

internal sealed class SqliteWriteQueue : IAsyncDisposable
{
    private readonly Channel<IWriteRequest> _channel;
    private readonly Task _writerTask;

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
        await _channel.Writer.WriteAsync(request, cancellationToken);
        return request;
    }

    internal async Task<T> EnqueueAsync<T>(Func<Task<T>> work, CancellationToken ct = default)
    {
        // Reentrancy: already inside the writer loop's async context — execute directly
        // to prevent deadlock from re-queuing behind ourselves.
        if (SqliteConnectionEnhancer.IsWriteLockHeld.Value)
            return await work();

        var request = new WriteRequest<T>(work);
        await _channel.Writer.WriteAsync(request, ct);
#if NETSTANDARD2_0
        return await request.Completion.Task;
#else
        return await request.Completion.Task.WaitAsync(ct);
#endif
    }

    private async Task RunAsync()
    {
#if NETSTANDARD2_0
        while (await _channel.Reader.WaitToReadAsync())
        {
            while (_channel.Reader.TryRead(out var req))
            {
                SqliteConnectionEnhancer.IsWriteLockHeld.Value = true;
                try   { await req.ExecuteAsync(); }
                finally { SqliteConnectionEnhancer.IsWriteLockHeld.Value = false; }
            }
        }
#else
        await foreach (var request in _channel.Reader.ReadAllAsync())
        {
            SqliteConnectionEnhancer.IsWriteLockHeld.Value = true;
            try
            {
                await request.ExecuteAsync();
            }
            finally
            {
                SqliteConnectionEnhancer.IsWriteLockHeld.Value = false;
            }
        }
#endif
    }

    public async ValueTask DisposeAsync()
    {
        _channel.Writer.Complete();
        await _writerTask;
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
            Completion.SetResult(await _work());
        }
        catch (Exception ex)
        {
            Completion.SetException(ex);
        }
    }
}
