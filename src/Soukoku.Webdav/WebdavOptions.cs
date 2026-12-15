namespace Soukoku.Webdav;

/// <summary>Configures resource limits and timeouts for one named WebDAV store.</summary>
/// <remarks>
/// Configure during registration, not while requests are running. Host and reverse-proxy limits
/// must be configured separately; these settings do not override them.
/// </remarks>
public sealed class WebdavOptions
{
    /// <summary>Gets or sets the maximum PUT body size in bytes. Defaults to 1 GiB; zero allows only empty bodies.</summary>
    public long MaxUploadBytes { get; set; } = 1L << 30;
    /// <summary>Gets or sets the XML request-body and PROPPATCH dead-property size limit in bytes. Defaults to 1 MiB.</summary>
    /// <remarks>Must be positive. The XML reader also applies this value as a document character limit.</remarks>
    public int MaxXmlBytes { get; set; } = 1 << 20;
    /// <summary>Gets or sets the maximum resources in a traversal, including its root. Defaults to 10,000.</summary>
    /// <remarks>Must be positive. Applies to operations such as recursive PROPFIND, COPY, MOVE, DELETE, and LOCK.</remarks>
    public int MaxEntries { get; set; } = 10_000;
    /// <summary>Gets or sets the lock lifetime when the client omits Timeout. Defaults to 30 minutes.</summary>
    /// <remarks>Must be at least one second and no greater than <see cref="MaxLockTimeout"/>.</remarks>
    public TimeSpan DefaultLockTimeout { get; set; } = TimeSpan.FromMinutes(30);
    /// <summary>Gets or sets the maximum granted lock lifetime, including requests for Infinite. Defaults to seven days.</summary>
    /// <remarks>Must be at least <see cref="DefaultLockTimeout"/> and at most <see cref="uint.MaxValue"/> seconds.</remarks>
    public TimeSpan MaxLockTimeout { get; set; } = TimeSpan.FromDays(7);
    /// <summary>Gets or sets the request timeout, including upload staging and response streaming. Defaults to five minutes.</summary>
    /// <remarks>Must be positive and no greater than <c>uint.MaxValue - 1</c> milliseconds.</remarks>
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
