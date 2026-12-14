using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Hosting;

namespace Soukoku.Webdav;

public static class RegisterExtensions
{
    public static IHostApplicationBuilder AddWebdav(this IHostApplicationBuilder app)
    {
        // TODO: determine what kind of services to add
        return app;
    }

    public static WebApplication UseWebdav(this WebApplication app)
    {
        // TODO: determine what kind of middleware to add or if WebApplication is the right type to extend
        return app;
    }
}
