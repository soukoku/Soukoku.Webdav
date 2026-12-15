using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Soukoku.Webdav;

/// <summary>Registers WebDAV services and maps ASP.NET Core WebDAV endpoints.</summary>
/// <example>
/// <code>
/// builder.Services.AddWebdav().AddPhysicalFileSystem(options =>
/// {
///     options.RootPath = Path.GetFullPath("content");
///     options.MetadataPath = Path.GetFullPath("metadata");
/// });
/// // Configure host authentication and authorization before requiring authorization.
/// app.MapWebdav("/dav").RequireAuthorization();
/// </code>
/// </example>
public static class RegisterExtensions
{
    /// <summary>Registers supporting services and returns a builder for adding named stores.</summary>
    /// <param name="services">The application's service collection.</param>
    /// <returns>A builder on the same service collection.</returns>
    /// <remarks>
    /// No store, authentication scheme, or authorization policy is added automatically.
    /// The default <see cref="IWebdavAuthorizer"/> allows resource access; use endpoint authorization
    /// and replace that service when per-resource rules are required.
    /// Authenticated lock owners need a stable name-identifier claim or identity name.
    /// Anonymous clients share an ownership identity but must still submit the required lock tokens.
    /// </remarks>
    public static WebdavBuilder AddWebdav(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IWebdavAuthorizer, AllowWebdavAuthorizer>();
        services.AddLogging();
        return new WebdavBuilder(services);
    }

    /// <summary>Registers WebDAV supporting services on a host builder.</summary>
    /// <param name="app">The host builder to configure.</param>
    /// <returns>The same host builder, not a <see cref="WebdavBuilder"/>.</returns>
    /// <remarks>
    /// This overload does not register a store or authentication. Use <c>app.Services.AddWebdav()</c>
    /// instead when chaining store registration.
    /// </remarks>
    public static IHostApplicationBuilder AddWebdav(this IHostApplicationBuilder app)
    {
        app.Services.AddWebdav();
        return app;
    }

    /// <summary>Maps WebDAV methods and descendant paths to a previously registered named store.</summary>
    /// <param name="endpoints">The application's endpoint route builder or a route group.</param>
    /// <param name="pattern">
    /// A literal mount path beginning with <c>/</c>, without route parameters, query, or fragment.
    /// Defaults to <c>/dav</c> and is relative to any enclosing route group.
    /// </param>
    /// <param name="storeName">The registered store name. Defaults to <c>default</c>.</param>
    /// <returns>An endpoint convention builder supporting conventions such as <c>RequireAuthorization()</c>.</returns>
    /// <exception cref="ArgumentException"><paramref name="pattern"/> is empty or is not a literal mount path.</exception>
    /// <exception cref="InvalidOperationException">No store with the given name is registered.</exception>
    /// <remarks>
    /// Authentication and authorization remain the host's responsibility; mapping alone permits anonymous
    /// access with the default resource authorizer. Mapping the same store under multiple paths shares
    /// its resource and lock state rather than creating isolated stores.
    /// </remarks>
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
