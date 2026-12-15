namespace Soukoku.Webdav;

/// <summary>Describes a resource and its HTTP content validators.</summary>
/// <param name="Path">The normalized, decoded, mount-relative path; the root collection is <c>/</c>.</param>
/// <param name="IsCollection">Whether the resource is a collection rather than a file.</param>
/// <param name="Length">The file length in bytes, or zero for a collection.</param>
/// <param name="Created">The resource's creation time.</param>
/// <param name="Modified">The last-modified time used for DAV properties and HTTP cache validation.</param>
/// <param name="ETag">
/// A valid quoted, strong HTTP entity tag for files, such as <c>"revision-1"</c>; may be null for collections.
/// The tag must change when file content changes.
/// </param>
/// <param name="Content">Optional stored file content metadata; may be null for collections.</param>
public sealed record WebdavResource(string Path, bool IsCollection, long Length,
    DateTimeOffset Created, DateTimeOffset Modified, string? ETag, WebdavContentMetadata? Content = null);
