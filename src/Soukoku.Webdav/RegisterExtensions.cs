using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Soukoku.Webdav;

public static class RegisterExtensions
{
    public static WebdavBuilder AddWebdav(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IWebdavAuthorizer, AllowWebdavAuthorizer>();
        services.AddLogging();
        return new WebdavBuilder(services);
    }

    public static IHostApplicationBuilder AddWebdav(this IHostApplicationBuilder app)
    {
        app.Services.AddWebdav();
        return app;
    }

    public static IEndpointConventionBuilder MapWebdav(
        this IEndpointRouteBuilder endpoints, string pattern = "/dav", string storeName = "default")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);
        if (!pattern.StartsWith('/') || pattern.Contains('{') || pattern.Contains('}') ||
            pattern.Contains('?') || pattern.Contains('#'))
            throw new ArgumentException("A literal absolute mount path is required.", nameof(pattern));

        var prefix = pattern.TrimEnd('/');
        var group = endpoints.MapGroup(prefix).WithMetadata(new ExcludeFromDescriptionAttribute());
        var mount = endpoints.ServiceProvider.GetRequiredKeyedService<WebdavMount>(storeName);
        var engine = new WebdavEngine(mount, prefix);
        group.MapMethods("/{**path}", WebdavEngine.SupportedMethods,
            (Microsoft.AspNetCore.Http.RequestDelegate)engine.InvokeAsync);
        group.Map("/{**path}", (Microsoft.AspNetCore.Http.RequestDelegate)engine.InvokeAsync);
        return group;
    }
}
