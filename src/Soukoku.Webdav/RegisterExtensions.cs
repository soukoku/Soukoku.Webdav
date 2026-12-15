using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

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

public sealed class WebdavBuilder(IServiceCollection services)
{
    public IServiceCollection Services { get; } = services;

    public WebdavBuilder AddPhysicalFileSystem(Action<PhysicalFileSystemOptions> configure,
        string name = "default", Action<WebdavOptions>? configureWebdav = null)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var options = new PhysicalFileSystemOptions();
        configure(options);
        if (!Path.IsPathFullyQualified(options.RootPath) || !Path.IsPathFullyQualified(options.MetadataPath))
            throw new ArgumentException("Absolute content and metadata directories are required.");
        var paths = new[] { Path.GetFullPath(options.RootPath), Path.GetFullPath(options.MetadataPath) };
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        bool Overlaps(string left, string right) =>
            left.Equals(right, comparison) ||
            left.StartsWith(Path.EndsInDirectorySeparator(right) ? right : right + Path.DirectorySeparatorChar, comparison) ||
            right.StartsWith(Path.EndsInDirectorySeparator(left) ? left : left + Path.DirectorySeparatorChar, comparison);
        if (Overlaps(paths[0], paths[1]) || Services
            .Select(d => d.ImplementationInstance).OfType<PhysicalStoreRegistration>()
            .Any(registration => registration.Paths.Any(old => paths.Any(path => Overlaps(old, path)))))
            throw new ArgumentException("Physical WebDAV stores and metadata directories must not overlap.");
        Services.AddSingleton(new PhysicalStoreRegistration(paths));
        return AddStore(_ => new PhysicalFileSystemStore(options), name, configureWebdav);
    }

    internal sealed record PhysicalStoreRegistration(string[] Paths);

    public WebdavBuilder AddStore(Func<IServiceProvider, IWebdavStore> factory,
        string name = "default", Action<WebdavOptions>? configure = null,
        Func<IServiceProvider, IWebdavLockManager>? locks = null,
        Func<IServiceProvider, IWebdavCoordinator>? coordinator = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(factory);
        if (Services.Any(d => d.ServiceType == typeof(WebdavMount) && Equals(d.ServiceKey, name)))
            throw new InvalidOperationException($"A WebDAV store named '{name}' is already registered.");
        var options = new WebdavOptions();
        configure?.Invoke(options);
        options.Validate();
        Services.AddKeyedSingleton<WebdavMount>(name, (provider, _) =>
        {
            var store = factory(provider);
            return new WebdavMount(store, options,
                locks?.Invoke(provider) ?? new InMemoryWebdavLockManager(
                    store.PathComparer, provider.GetRequiredService<TimeProvider>(),
                    provider.GetRequiredService<ILogger<InMemoryWebdavLockManager>>()),
                coordinator?.Invoke(provider) ?? new WebdavCoordinator());
        });
        return this;
    }
}
