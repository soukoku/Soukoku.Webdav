using System.Xml.Linq;

namespace Soukoku.Webdav;

/// <summary>Tracks shared and exclusive WebDAV write locks for a mount.</summary>
/// <remarks>
/// The engine serializes calls with resource mutations through <see cref="IWebdavCoordinator"/>
/// and checks submitted tokens and principal ownership. Implementations must expire locks before
/// using them and use the store's path comparison rules. A shared lock manager alone does not make
/// a multi-instance deployment safe; storage and coordination must also be consistent across instances.
/// </remarks>
public interface IWebdavLockManager
{
    /// <summary>Gets a snapshot of all unexpired locks, with their remaining lifetimes.</summary>
    /// <returns>Active locks whose <see cref="WebdavLock.Timeout"/> is the remaining duration.</returns>
    IReadOnlyList<WebdavLock> GetActiveLocks();

    /// <summary>Creates a write lock, rejecting incompatible overlapping locks.</summary>
    /// <param name="path">The normalized, mount-relative lock root, beginning with <c>/</c>.</param>
    /// <param name="principal">The opaque identity key supplied by the engine, not the owner XML.</param>
    /// <param name="shared">Whether compatible shared locks may cover the same resources.</param>
    /// <param name="infiniteDepth">Whether coverage extends to all descendants, including future children.</param>
    /// <param name="owner">Optional descriptive owner XML. Copy it rather than retaining mutable input.</param>
    /// <param name="timeout">The granted positive duration, already bounded by the mount options.</param>
    /// <returns>The new lock with a unique, non-reused token.</returns>
    /// <exception cref="WebdavException">An overlapping lock conflicts with the requested scope (HTTP 423).</exception>
    /// <remarks>This method tracks the lock only; the engine creates a file for an unmapped lock root.</remarks>
    WebdavLock Create(string path, string principal, bool shared, bool infiniteDepth,
        XElement? owner, TimeSpan timeout);

    /// <summary>Renews an existing, unexpired lock without changing its token or coverage.</summary>
    /// <param name="token">The exact, case-sensitive lock token.</param>
    /// <param name="timeout">The new positive lifetime starting at refresh, bounded by the mount options.</param>
    /// <returns>The refreshed lock.</returns>
    /// <exception cref="WebdavException">The token no longer identifies an active lock (HTTP 412).</exception>
    WebdavLock Refresh(string token, TimeSpan timeout);

    /// <summary>Removes a lock, doing nothing if the token is not present.</summary>
    /// <param name="token">The exact, case-sensitive lock token.</param>
    void Remove(string token);
}
