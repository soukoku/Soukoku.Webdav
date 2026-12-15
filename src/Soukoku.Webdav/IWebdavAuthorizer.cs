using Microsoft.AspNetCore.Http;

namespace Soukoku.Webdav;

/// <summary>Provides per-resource authorization in addition to host authentication and endpoint policies.</summary>
/// <remarks>
/// The default implementation allows access. Register a replacement to enforce resource-specific rules.
/// A request can cause multiple checks, including parents, descendants, and COPY/MOVE destinations;
/// do not authorize solely by the request URL or HTTP method.
/// </remarks>
public interface IWebdavAuthorizer
{
    /// <summary>Determines whether the current user may perform an operation on a resource.</summary>
    /// <param name="context">The request context containing the host-authenticated user.</param>
    /// <param name="access">The store, normalized resource path, and operation to authorize.</param>
    /// <param name="cancellationToken">A token that cancels the check.</param>
    /// <returns><see langword="true"/> to allow access; <see langword="false"/> to deny it.</returns>
    /// <remarks>
    /// Paths may not exist yet. Checks may run before the coordination lease is acquired and must not
    /// mutate resources or assume exclusive access.
    /// </remarks>
    ValueTask<bool> AuthorizeAsync(HttpContext context, WebdavAccess access,
        CancellationToken cancellationToken);
}
