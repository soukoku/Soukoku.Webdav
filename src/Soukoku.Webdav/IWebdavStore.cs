using System.Xml.Linq;

namespace Soukoku.Webdav;

/// <summary>Provides writable resources and persistent XML properties for a WebDAV mount.</summary>
/// <remarks>
/// Paths are decoded, normalized, mount-relative paths beginning with <c>/</c>; the root is <c>/</c>.
/// They are not physical paths or URLs and have no trailing slash except at the root.
/// The engine coordinates store calls with locks and mutations through <see cref="IWebdavCoordinator"/>.
/// Returned read streams are consumed after that coordination lease is released.
/// Implementations must enforce their storage boundary and report failures, for example with
/// <see cref="WebdavException"/>, rather than silently ignoring them.
/// </remarks>
public interface IWebdavStore
{
    /// <summary>Gets the path equality rules used for resource identity, ancestry, and lock coverage.</summary>
    StringComparer PathComparer { get; }

    /// <summary>Gets a resource's metadata without opening a response stream.</summary>
    /// <param name="path">The normalized resource path, including <c>/</c> for the root collection.</param>
    /// <param name="cancellationToken">A token that cancels the operation.</param>
    /// <returns>The resource, or <see langword="null"/> if it does not exist.</returns>
    ValueTask<WebdavResource?> GetAsync(string path, CancellationToken cancellationToken);

    /// <summary>Enumerates a collection's immediate children, excluding the collection itself.</summary>
    /// <param name="path">The normalized path of an existing collection.</param>
    /// <param name="cancellationToken">A token that cancels enumeration.</param>
    /// <returns>Child metadata with paths relative to the mount, not to the parent collection.</returns>
    /// <remarks>The engine performs recursion and traversal-limit enforcement.</remarks>
    IAsyncEnumerable<WebdavResource> GetChildrenAsync(string path, CancellationToken cancellationToken);

    /// <summary>Opens an existing non-collection resource for reading from the beginning.</summary>
    /// <param name="path">The normalized resource path.</param>
    /// <param name="cancellationToken">A token that cancels opening the stream.</param>
    /// <returns>A readable stream whose ownership transfers to the caller.</returns>
    /// <remarks>
    /// The stream must remain usable during subsequent mutations after the coordination lease is released.
    /// Return a seekable stream to support HTTP byte-range responses.
    /// </remarks>
    ValueTask<Stream> OpenReadAsync(string path, CancellationToken cancellationToken);

    /// <summary>Creates or replaces a file's content and content metadata.</summary>
    /// <param name="path">The normalized file path; its parent collection already exists.</param>
    /// <param name="content">The content to read from its current position. Leave this stream open.</param>
    /// <param name="metadata">The replacement content metadata; null fields remove previous values.</param>
    /// <param name="cancellationToken">A token that cancels the operation.</param>
    /// <returns>A task that completes when the write has finished.</returns>
    /// <remarks>
    /// Preserve existing dead properties. Stage content before replacement to avoid destroying an
    /// existing file when reading the upload fails.
    /// </remarks>
    ValueTask PutAsync(string path, Stream content, WebdavContentMetadata metadata,
        CancellationToken cancellationToken);

    /// <summary>Creates a collection whose parent already exists.</summary>
    /// <param name="path">The normalized path of the new collection.</param>
    /// <param name="cancellationToken">A token that cancels the operation.</param>
    /// <returns>A task that completes when the collection has been created.</returns>
    ValueTask CreateCollectionAsync(string path, CancellationToken cancellationToken);

    /// <summary>Moves a resource, including descendants and their stored properties, to another path.</summary>
    /// <param name="source">The normalized path of the existing source.</param>
    /// <param name="destination">The normalized destination path, whose parent exists.</param>
    /// <param name="cancellationToken">A token that cancels the operation.</param>
    /// <returns>A task that completes when the move has finished.</returns>
    /// <remarks>
    /// The engine handles lock changes and removes an overwritten destination first when either resource
    /// is a collection. An existing file destination may remain and must be replaced.
    /// Destination validators must describe the new content at the destination URL.
    /// </remarks>
    ValueTask MoveAsync(string source, string destination, CancellationToken cancellationToken);

    /// <summary>Deletes a file or an empty collection and its stored properties.</summary>
    /// <param name="path">The normalized path of the resource to delete.</param>
    /// <param name="cancellationToken">A token that cancels the operation.</param>
    /// <returns>A task that completes when deletion has finished.</returns>
    /// <remarks>The engine deletes collection children first; recursive deletion is not required here.</remarks>
    ValueTask DeleteAsync(string path, CancellationToken cancellationToken);

    /// <summary>Gets a resource's custom XML (dead) properties, excluding engine-managed live properties.</summary>
    /// <param name="path">The normalized resource path.</param>
    /// <param name="cancellationToken">A token that cancels the operation.</param>
    /// <returns>
    /// A property snapshot keyed by expanded XML name, with each value containing the complete property
    /// element. Return an empty dictionary when no dead properties exist.
    /// </returns>
    /// <remarks>Callers may edit returned XML elements; do not expose mutable internal property state.</remarks>
    ValueTask<IReadOnlyDictionary<XName, XElement>> GetPropertiesAsync(
        string path, CancellationToken cancellationToken);

    /// <summary>Atomically replaces all of a resource's dead properties, not just changed entries.</summary>
    /// <param name="path">The normalized resource path.</param>
    /// <param name="properties">
    /// The complete replacement property set. Each key must match its element's expanded name.
    /// An empty dictionary removes all dead properties.
    /// </param>
    /// <param name="cancellationToken">A token that cancels the operation.</param>
    /// <returns>A task that completes when the property set has been persisted.</returns>
    /// <remarks>
    /// Preserve separately managed content metadata. Commit the whole batch or leave the previous
    /// property set intact on failure. Do not retain caller-owned mutable XML elements.
    /// </remarks>
    ValueTask SetPropertiesAsync(string path, IReadOnlyDictionary<XName, XElement> properties,
        CancellationToken cancellationToken);
}
