namespace Soukoku.Webdav;

/// <summary>Serializes a mount's resource checks, mutations, and lock-manager operations.</summary>
/// <remarks>
/// A lease must exclude other coordinated operations until disposed so that checking a lock and
/// committing a mutation cannot race. Distributed stores require coordination across all writers,
/// not just an in-process semaphore.
/// </remarks>
public interface IWebdavCoordinator
{
    /// <summary>Waits for exclusive access to the mount's coordinated state.</summary>
    /// <param name="cancellationToken">A token that cancels waiting for access.</param>
    /// <returns>A lease that the caller must asynchronously dispose to release access.</returns>
    ValueTask<IAsyncDisposable> EnterAsync(CancellationToken cancellationToken);
}
