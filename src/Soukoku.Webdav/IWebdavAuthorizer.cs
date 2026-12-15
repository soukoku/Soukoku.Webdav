using Microsoft.AspNetCore.Http;

namespace Soukoku.Webdav;

public interface IWebdavAuthorizer
{
    ValueTask<bool> AuthorizeAsync(HttpContext context, WebdavAccess access,
        CancellationToken cancellationToken);
}
