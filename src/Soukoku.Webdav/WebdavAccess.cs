namespace Soukoku.Webdav;

/// <summary>Describes a resource-level authorization check.</summary>
/// <param name="Store">The store containing, or intended to contain, the resource.</param>
/// <param name="Path">The normalized, decoded, mount-relative path beginning with <c>/</c>, not a URL.</param>
/// <param name="Operation">The required permission, which may concern a parent or COPY/MOVE destination.</param>
public sealed record WebdavAccess(IWebdavStore Store, string Path, WebdavOperation Operation);
