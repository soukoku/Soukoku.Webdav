namespace Soukoku.Webdav;

/// <summary>Coordinates one mount's operations with an in-process semaphore.</summary>
/// <remarks>
/// This coordinator does not synchronize other processes. Leases are non-reentrant and must be
/// disposed exactly once. When registered through <see cref="WebdavBuilder"/>, the mount owns its lifetime.
/// </remarks>
public sealed class WebdavCoordinator : IWebdavCoordinator, IDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);

    /// <inheritdoc/>
    public async ValueTask<IAsyncDisposable> EnterAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        return new Lease(gate);
    }

    /// <summary>Releases the underlying semaphore after all requests and leases have finished.</summary>
    public void Dispose() => gate.Dispose();

    private sealed class Lease(SemaphoreSlim gate) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            gate.Release();
            return ValueTask.CompletedTask;
        }
    }
}
