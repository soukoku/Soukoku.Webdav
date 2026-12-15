using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Soukoku.Webdav;

/// <summary>Registers named WebDAV stores and their lock managers and coordinators.</summary>
/// <param name="services">The service collection configured by <see cref="RegisterExtensions.AddWebdav(IServiceCollection)"/>.</param>
/// <remarks>Obtain this builder from <c>services.AddWebdav()</c> so required supporting services are registered.</remarks>
public sealed class WebdavBuilder(IServiceCollection services)
{
    /// <summary>Gets the service collection, for example to register a custom <see cref="IWebdavAuthorizer"/>.</summary>
    public IServiceCollection Services { get; } = services;

    /// <summary>Registers a named physical store with persistent properties and in-process locking.</summary>
    /// <param name="configure">Sets absolute, non-overlapping content and metadata directories.</param>
    /// <param name="name">The unique store name used when mapping endpoints. Defaults to <c>default</c>.</param>
    /// <param name="configureWebdav">Optional resource limits and timeouts for this store.</param>
    /// <returns>This builder for further registrations.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is null.</exception>
    /// <exception cref="ArgumentException">A path is not absolute, directories overlap, or the name or limits are invalid.</exception>
    /// <exception cref="InvalidOperationException">The store name is already registered.</exception>
    /// <remarks>
    /// This configuration is for a single application instance without unrelated external writers.
    /// Locks are lost on restart. Content and property metadata are not one crash-atomic transaction.
    /// </remarks>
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

    /// <summary>Registers a named store with optional custom locking and coordination.</summary>
    /// <param name="factory">Creates the store once from the application's root service provider.</param>
    /// <param name="name">The unique store name used when mapping endpoints. Defaults to <c>default</c>.</param>
    /// <param name="configure">Optional resource limits and timeouts, applied during registration.</param>
    /// <param name="locks">
    /// Creates the mount's lock manager, or null to use <see cref="InMemoryWebdavLockManager"/>.
    /// </param>
    /// <param name="coordinator">
    /// Creates the mount's coordinator, or null to use the in-process <see cref="WebdavCoordinator"/>.
    /// </param>
    /// <returns>This builder for further registrations.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="factory"/> is null.</exception>
    /// <exception cref="ArgumentException">The name is empty or the configured limits are invalid.</exception>
    /// <exception cref="InvalidOperationException">The store name is already registered.</exception>
    /// <remarks>
    /// Instances are singletons per store name and must not depend on scoped services. Factories transfer
    /// ownership to the mount, which disposes returned instances implementing <see cref="IDisposable"/>.
    /// Do not share owned disposable instances between mounts. A distributed deployment requires
    /// compatible storage, locks, and cross-instance coordination; replacing only the lock manager is insufficient.
    /// </remarks>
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
