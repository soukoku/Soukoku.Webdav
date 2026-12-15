using System.Xml.Linq;

namespace Soukoku.Webdav;

/// <summary>Describes a shared or exclusive write lock managed by <see cref="IWebdavLockManager"/>.</summary>
/// <param name="Path">The normalized, mount-relative lock root, beginning with <c>/</c>.</param>
/// <param name="Token">The unique, case-sensitive lock token; clients must treat it as opaque.</param>
/// <param name="Principal">The engine's opaque ownership key, distinct from descriptive owner XML.</param>
/// <param name="Shared">Whether this lock permits other shared locks over the same resources.</param>
/// <param name="InfiniteDepth">Whether coverage includes all current and future descendants.</param>
/// <param name="Owner">Optional descriptive XML supplied by the client; it is not proof of identity.</param>
/// <param name="Timeout">
/// The granted lifetime on creation or refresh, or remaining lifetime in
/// <see cref="IWebdavLockManager.GetActiveLocks"/> snapshots.
/// </param>
/// <param name="Timestamp">
/// An opaque lock-manager timestamp. The in-memory implementation uses <see cref="TimeProvider.GetTimestamp"/>,
/// not a wall-clock or Unix timestamp.
/// </param>
/// <remarks>A depth-zero collection lock protects membership, not the content of existing children.</remarks>
public sealed record WebdavLock(string Path, string Token, string Principal, bool Shared,
    bool InfiniteDepth, XElement? Owner, TimeSpan Timeout, long Timestamp);
