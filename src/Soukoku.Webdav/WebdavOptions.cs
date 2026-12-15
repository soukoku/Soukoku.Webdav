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
