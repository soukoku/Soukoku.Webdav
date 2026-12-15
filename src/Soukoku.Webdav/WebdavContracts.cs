using System.Security.Claims;
using System.Xml.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Soukoku.Webdav;

public sealed class WebdavOptions
{
    public long MaxUploadBytes { get; set; } = 1L << 30;
    public int MaxXmlBytes { get; set; } = 1 << 20;
    public int MaxEntries { get; set; } = 10_000;
    public TimeSpan DefaultLockTimeout { get; set; } = TimeSpan.FromMinutes(30);
    public TimeSpan MaxLockTimeout { get; set; } = TimeSpan.FromDays(7);
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromMinutes(5);

    internal void Validate()
    {
        if (MaxUploadBytes < 0 || MaxXmlBytes < 1 || MaxEntries < 1 ||
            DefaultLockTimeout.TotalSeconds < 1 || MaxLockTimeout < DefaultLockTimeout ||
            MaxLockTimeout.TotalSeconds > uint.MaxValue || RequestTimeout <= TimeSpan.Zero ||
            RequestTimeout.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentException("Invalid WebDAV resource limits or timeouts.");
    }
}

public sealed record WebdavContentMetadata(string? ContentType = null, string? ContentLanguage = null);

public sealed record WebdavResource(string Path, bool IsCollection, long Length,
    DateTimeOffset Created, DateTimeOffset Modified, string? ETag, WebdavContentMetadata? Content = null);

public interface IWebdavStore
{
    StringComparer PathComparer { get; }
    ValueTask<WebdavResource?> GetAsync(string path, CancellationToken cancellationToken);
    IAsyncEnumerable<WebdavResource> GetChildrenAsync(string path, CancellationToken cancellationToken);
    ValueTask<Stream> OpenReadAsync(string path, CancellationToken cancellationToken);
    ValueTask PutAsync(string path, Stream content, WebdavContentMetadata metadata,
        CancellationToken cancellationToken);
    ValueTask CreateCollectionAsync(string path, CancellationToken cancellationToken);
    ValueTask MoveAsync(string source, string destination, CancellationToken cancellationToken);
    ValueTask DeleteAsync(string path, CancellationToken cancellationToken);
    ValueTask<IReadOnlyDictionary<XName, XElement>> GetPropertiesAsync(
        string path, CancellationToken cancellationToken);
    ValueTask SetPropertiesAsync(string path, IReadOnlyDictionary<XName, XElement> properties,
        CancellationToken cancellationToken);
}

public enum WebdavOperation
{
    Read,
    Write,
    Create,
    Delete,
    ReadProperties,
    WriteProperties,
    Lock
}

public sealed record WebdavAccess(IWebdavStore Store, string Path, WebdavOperation Operation);

public interface IWebdavAuthorizer
{
    ValueTask<bool> AuthorizeAsync(HttpContext context, WebdavAccess access,
        CancellationToken cancellationToken);
}

internal sealed class AllowWebdavAuthorizer : IWebdavAuthorizer
{
    public ValueTask<bool> AuthorizeAsync(HttpContext context, WebdavAccess access,
        CancellationToken cancellationToken) => ValueTask.FromResult(true);
}

public interface IWebdavCoordinator
{
    ValueTask<IAsyncDisposable> EnterAsync(CancellationToken cancellationToken);
}

public sealed class WebdavCoordinator : IWebdavCoordinator, IDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);

    public async ValueTask<IAsyncDisposable> EnterAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        return new Lease(gate);
    }

    public void Dispose() => gate.Dispose();

    private sealed class Lease(SemaphoreSlim gate) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            gate.Release();
            return ValueTask.CompletedTask;
        }
    }
}

public sealed record WebdavLock(string Path, string Token, string Principal, bool Shared,
    bool InfiniteDepth, XElement? Owner, TimeSpan Timeout, long Timestamp);

// Calls are serialized with mutations by the mount's coordinator.
public interface IWebdavLockManager
{
    IReadOnlyList<WebdavLock> GetActiveLocks();
    WebdavLock Create(string path, string principal, bool shared, bool infiniteDepth,
        XElement? owner, TimeSpan timeout);
    WebdavLock Refresh(string token, TimeSpan timeout);
    void Remove(string token);
}

public sealed class InMemoryWebdavLockManager(StringComparer comparer, TimeProvider timeProvider,
    ILogger<InMemoryWebdavLockManager>? logger = null)
    : IWebdavLockManager
{
    private readonly Dictionary<string, WebdavLock> locks = new(StringComparer.Ordinal);

    public IReadOnlyList<WebdavLock> GetActiveLocks()
    {
        foreach (var item in locks.Values.ToArray())
            if (timeProvider.GetElapsedTime(item.Timestamp) >= item.Timeout)
            {
                locks.Remove(item.Token);
                logger?.LogDebug("WebDAV lock expired at {Path}.", item.Path);
            }
        return locks.Values.Select(item => item with
        {
            Owner = item.Owner is null ? null : new XElement(item.Owner),
            Timeout = item.Timeout - timeProvider.GetElapsedTime(item.Timestamp)
        }).ToArray();
    }

    public WebdavLock Create(string path, string principal, bool shared, bool infiniteDepth,
        XElement? owner, TimeSpan timeout)
    {
        var conflict = GetActiveLocks().FirstOrDefault(item =>
                (Covers(item, path) || infiniteDepth && WebdavPath.IsWithin(item.Path, path, comparer)) &&
                (!shared || !item.Shared));
        if (conflict is not null)
            throw new WebdavException(423, "The requested lock conflicts with an existing lock.",
                "no-conflicting-lock", conflict.Path);
        var item = new WebdavLock(path, $"urn:uuid:{Guid.NewGuid():D}", principal, shared,
            infiniteDepth, owner is null ? null : new XElement(owner), timeout, timeProvider.GetTimestamp());
        locks.Add(item.Token, item);
        logger?.LogDebug("WebDAV {Scope} write lock acquired at {Path}. Depth infinity: {InfiniteDepth}",
            shared ? "shared" : "exclusive", path, infiniteDepth);
        return item;
    }

    public WebdavLock Refresh(string token, TimeSpan timeout)
    {
        _ = GetActiveLocks();
        if (!locks.TryGetValue(token, out var item))
            throw new WebdavException(412, "The lock no longer exists.");
        item = item with { Timeout = timeout, Timestamp = timeProvider.GetTimestamp() };
        locks[token] = item;
        logger?.LogDebug("WebDAV write lock refreshed at {Path}.", item.Path);
        return item;
    }

    public void Remove(string token)
    {
        if (locks.Remove(token, out var item))
            logger?.LogDebug("WebDAV write lock released at {Path}.", item.Path);
    }

    private bool Covers(WebdavLock item, string path) =>
        comparer.Equals(item.Path, path) || item.InfiniteDepth && WebdavPath.IsWithin(path, item.Path, comparer);
}

internal sealed class WebdavMount(IWebdavStore store, WebdavOptions options,
    IWebdavLockManager locks, IWebdavCoordinator coordinator) : IDisposable
{
    public IWebdavStore Store { get; } = store;
    public WebdavOptions Options { get; } = options;
    public IWebdavLockManager Locks { get; } = locks;
    public IWebdavCoordinator Coordinator { get; } = coordinator;

    public void Dispose()
    {
        (Store as IDisposable)?.Dispose();
        (Locks as IDisposable)?.Dispose();
        (Coordinator as IDisposable)?.Dispose();
    }
}

public sealed class WebdavException(int statusCode, string message, string? condition = null,
    string? resourcePath = null)
    : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public string? Condition { get; } = condition;
    public string? ResourcePath { get; } = resourcePath;
}

internal static class WebdavPath
{
    public static string Normalize(string path)
    {
        if (path.Length == 0 || path == "/")
            return "/";
        if (!path.StartsWith('/') || path.Contains('\\') || path.Contains('\0'))
            throw new WebdavException(400, "Invalid resource path.");
        var segments = path.TrimEnd('/').Split('/').Skip(1).ToArray();
        if (segments.Any(s => s.Length == 0 || s is "." or ".." || s.Contains(':') ||
                s.EndsWith(' ') || s.EndsWith('.') || s.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            throw new WebdavException(400, "Invalid resource path.");
        return "/" + string.Join('/', segments);
    }

    public static string Parent(string path) => path[..Math.Max(1, path.LastIndexOf('/'))];

    public static bool IsWithin(string path, string root, StringComparer comparer) =>
        comparer.Equals(path, root) || path.Length > root.Length &&
        comparer.Equals(path[..(root == "/" ? 1 : root.Length + 1)], root == "/" ? "/" : root + "/");

    public static string Principal(ClaimsPrincipal user) =>
        user.FindFirst(ClaimTypes.NameIdentifier)?.Value is { } id
            ? $"{user.Identity?.AuthenticationType}:{user.FindFirst(ClaimTypes.NameIdentifier)?.Issuer}:{id}"
            : user.Identity?.IsAuthenticated == true && user.Identity.Name is { } name
                ? $"{user.Identity.AuthenticationType}:{name}"
                : user.Identity?.IsAuthenticated == true
                    ? throw new WebdavException(403, "Lock ownership requires a stable user identifier.")
                    : "anonymous";
}
