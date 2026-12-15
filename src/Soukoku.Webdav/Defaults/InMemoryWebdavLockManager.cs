using System.Xml.Linq;
using Microsoft.Extensions.Logging;

namespace Soukoku.Webdav;

public sealed class InMemoryWebdavLockManager(StringComparer comparer, TimeProvider timeProvider,
    ILogger<InMemoryWebdavLockManager>? logger = null)
    : IWebdavLockManager
{
    private readonly Dictionary<string, WebdavLock> locks = new(StringComparer.Ordinal);

    public IReadOnlyList<WebdavLock> GetActiveLocks()
    {
        foreach (var item in locks.Values.ToArray())
            if (timeProvider.GetElapsedTime(item.Timestamp) >= item.Timeout)
            {
                locks.Remove(item.Token);
                logger?.LogDebug("WebDAV lock expired at {Path}.", item.Path);
            }
        return locks.Values.Select(item => item with
        {
            Owner = item.Owner is null ? null : new XElement(item.Owner),
            Timeout = item.Timeout - timeProvider.GetElapsedTime(item.Timestamp)
        }).ToArray();
    }

    public WebdavLock Create(string path, string principal, bool shared, bool infiniteDepth,
        XElement? owner, TimeSpan timeout)
    {
        var conflict = GetActiveLocks().FirstOrDefault(item =>
                (Covers(item, path) || infiniteDepth && WebdavPath.IsWithin(item.Path, path, comparer)) &&
                (!shared || !item.Shared));
        if (conflict is not null)
            throw new WebdavException(423, "The requested lock conflicts with an existing lock.",
                "no-conflicting-lock", conflict.Path);
        var item = new WebdavLock(path, $"urn:uuid:{Guid.NewGuid():D}", principal, shared,
            infiniteDepth, owner is null ? null : new XElement(owner), timeout, timeProvider.GetTimestamp());
        locks.Add(item.Token, item);
        logger?.LogDebug("WebDAV {Scope} write lock acquired at {Path}. Depth infinity: {InfiniteDepth}",
            shared ? "shared" : "exclusive", path, infiniteDepth);
        return item;
    }

    public WebdavLock Refresh(string token, TimeSpan timeout)
    {
        _ = GetActiveLocks();
        if (!locks.TryGetValue(token, out var item))
            throw new WebdavException(412, "The lock no longer exists.");
        item = item with { Timeout = timeout, Timestamp = timeProvider.GetTimestamp() };
        locks[token] = item;
        logger?.LogDebug("WebDAV write lock refreshed at {Path}.", item.Path);
        return item;
    }

    public void Remove(string token)
    {
        if (locks.Remove(token, out var item))
            logger?.LogDebug("WebDAV write lock released at {Path}.", item.Path);
    }

    private bool Covers(WebdavLock item, string path) =>
        comparer.Equals(item.Path, path) || item.InfiniteDepth && WebdavPath.IsWithin(path, item.Path, comparer);
}
