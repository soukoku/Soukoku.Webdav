using System.Xml.Linq;

namespace Soukoku.Webdav;

// Calls are serialized with mutations by the mount's coordinator.
public interface IWebdavLockManager
{
    IReadOnlyList<WebdavLock> GetActiveLocks();
    WebdavLock Create(string path, string principal, bool shared, bool infiniteDepth,
        XElement? owner, TimeSpan timeout);
    WebdavLock Refresh(string token, TimeSpan timeout);
    void Remove(string token);
}
