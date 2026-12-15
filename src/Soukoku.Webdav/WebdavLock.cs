using System.Xml.Linq;

namespace Soukoku.Webdav;

public sealed record WebdavLock(string Path, string Token, string Principal, bool Shared,
    bool InfiniteDepth, XElement? Owner, TimeSpan Timeout, long Timestamp);
