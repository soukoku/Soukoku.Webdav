using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Soukoku.Webdav;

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
