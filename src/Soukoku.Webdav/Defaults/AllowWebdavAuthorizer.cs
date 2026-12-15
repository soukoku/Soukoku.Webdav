using Microsoft.AspNetCore.Http;

namespace Soukoku.Webdav;

internal sealed class AllowWebdavAuthorizer : IWebdavAuthorizer
{
    public ValueTask<bool> AuthorizeAsync(HttpContext context, WebdavAccess access,
        CancellationToken cancellationToken) => ValueTask.FromResult(true);
}
