namespace Soukoku.Webdav;

public sealed record WebdavResource(string Path, bool IsCollection, long Length,
    DateTimeOffset Created, DateTimeOffset Modified, string? ETag, WebdavContentMetadata? Content = null);
