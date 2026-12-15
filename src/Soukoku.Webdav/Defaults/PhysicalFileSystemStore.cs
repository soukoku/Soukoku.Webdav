using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;

namespace Soukoku.Webdav;

/// <summary>Stores WebDAV resources in a physical directory and persistent properties in a separate XML snapshot.</summary>
/// <remarks>
/// Intended for a single process without unrelated external writers. Calls require external coordination;
/// registration through <see cref="WebdavBuilder"/> supplies it. Symbolic links and reparse points are rejected.
/// File metadata reads hash the entire content to produce a strong SHA-256 entity tag.
/// File replacement and property-snapshot replacement are individually atomic, not a combined transaction.
/// </remarks>
public sealed class PhysicalFileSystemStore : IWebdavStore
{
    private static readonly XNamespace Dav = "DAV:";
    private readonly string root;
    private readonly string metadata;
    private readonly string propertyFile;
    private Dictionary<string, Dictionary<XName, XElement>> properties;

    /// <summary>Creates missing directories and loads the persistent property snapshot, if present.</summary>
    /// <param name="options">Absolute, non-overlapping content and metadata directory paths.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentException">The configured directories are not absolute or overlap.</exception>
    /// <exception cref="WebdavException">A directory path traverses a symbolic link or reparse point.</exception>
    /// <remarks>Invalid stored XML and filesystem failures propagate to the caller; metadata is not silently discarded.</remarks>
    public PhysicalFileSystemStore(PhysicalFileSystemOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!Path.IsPathFullyQualified(options.RootPath) || !Path.IsPathFullyQualified(options.MetadataPath))
            throw new ArgumentException("Absolute content and metadata directories are required.");
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.RootPath));
        metadata = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.MetadataPath));
        if (ContainsDirectory(root, metadata) || ContainsDirectory(metadata, root))
            throw new ArgumentException("Content and metadata directories must not overlap.");
        EnsureNoLinks(root);
        EnsureNoLinks(metadata);
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(metadata);
        propertyFile = Path.Combine(metadata, "properties.xml");
        properties = ReadProperties();
    }

    /// <summary>Gets ordinal, case-insensitive comparison on Windows and ordinal comparison elsewhere.</summary>
    public StringComparer PathComparer { get; } =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <inheritdoc/>
    public async ValueTask<WebdavResource?> GetAsync(string path, CancellationToken cancellationToken)
    {
        var physical = Resolve(path);
        if (Directory.Exists(physical))
        {
            var directory = new DirectoryInfo(physical);
            return new WebdavResource(path, true, 0, directory.CreationTimeUtc, directory.LastWriteTimeUtc, null);
        }
        if (!File.Exists(physical))
            return null;
        await using var stream = OpenFile(physical);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        var file = new FileInfo(physical);
        properties.TryGetValue(path, out var values);
        return new WebdavResource(path, false, stream.Length, file.CreationTimeUtc, file.LastWriteTimeUtc,
            $"\"{Convert.ToHexString(hash)}\"", new WebdavContentMetadata(
                values?.GetValueOrDefault(Dav + "getcontenttype")?.Value,
                values?.GetValueOrDefault(Dav + "getcontentlanguage")?.Value));
    }

    /// <inheritdoc/>
    public async IAsyncEnumerable<WebdavResource> GetChildrenAsync(string path,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var child in Directory.EnumerateFileSystemEntries(Resolve(path)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var childPath = (path == "/" ? "" : path) + "/" + Path.GetFileName(child);
            var resource = await GetAsync(childPath, cancellationToken);
            if (resource is not null)
                yield return resource;
        }
    }

    /// <inheritdoc/>
    public ValueTask<Stream> OpenReadAsync(string path, CancellationToken cancellationToken) =>
        ValueTask.FromResult<Stream>(OpenFile(Resolve(path)));

    /// <inheritdoc/>
    public async ValueTask PutAsync(string path, Stream content, WebdavContentMetadata contentMetadata,
        CancellationToken cancellationToken)
    {
        var destination = Resolve(path);
        var temporary = Path.Combine(Path.GetDirectoryName(destination)!, $".webdav-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 81920, FileOptions.Asynchronous))
            {
                await content.CopyToAsync(stream, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, destination, true);
            var updated = new Dictionary<string, Dictionary<XName, XElement>>(properties, PathComparer);
            var values = properties.TryGetValue(path, out var old)
                ? new Dictionary<XName, XElement>(old) : [];
            values.Remove(Dav + "getcontenttype");
            values.Remove(Dav + "getcontentlanguage");
            if (contentMetadata.ContentType is { } contentType)
                values[Dav + "getcontenttype"] = new XElement(Dav + "getcontenttype", contentType);
            if (contentMetadata.ContentLanguage is { } language)
                values[Dav + "getcontentlanguage"] = new XElement(Dav + "getcontentlanguage", language);
            if (values.Count == 0)
                updated.Remove(path);
            else
                updated[path] = values;
            await PersistPropertiesAsync(updated, cancellationToken);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    /// <inheritdoc/>
    public ValueTask CreateCollectionAsync(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Resolve(path));
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public async ValueTask DeleteAsync(string path, CancellationToken cancellationToken)
    {
        var physical = Resolve(path);
        if (Directory.Exists(physical))
            Directory.Delete(physical);
        else
            File.Delete(physical);
        if (properties.ContainsKey(path))
        {
            var updated = new Dictionary<string, Dictionary<XName, XElement>>(properties, PathComparer);
            updated.Remove(path);
            await PersistPropertiesAsync(updated, cancellationToken);
        }
    }

    /// <inheritdoc/>
    public async ValueTask MoveAsync(string source, string destination, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var sourcePath = Resolve(source);
        var destinationPath = Resolve(destination);
        var updated = new Dictionary<string, Dictionary<XName, XElement>>(properties, PathComparer);
        foreach (var key in updated.Keys.Where(key => WebdavPath.IsWithin(key, destination, PathComparer)).ToArray())
            updated.Remove(key);
        foreach (var key in properties.Keys.Where(key => WebdavPath.IsWithin(key, source, PathComparer)))
        {
            updated[destination + key[source.Length..]] = properties[key];
            updated.Remove(key);
        }
        // Cache validators belong to destination URLs, not the older source files.
        var modified = DateTime.UtcNow;
        if (Directory.Exists(sourcePath))
        {
            Directory.Move(sourcePath, destinationPath);
            foreach (var file in Directory.EnumerateFiles(destinationPath, "*", SearchOption.AllDirectories))
                File.SetLastWriteTimeUtc(file, modified);
        }
        else
        {
            File.Move(sourcePath, destinationPath, true);
            File.SetLastWriteTimeUtc(destinationPath, modified);
        }
        await PersistPropertiesAsync(updated, cancellationToken);
    }

    /// <inheritdoc/>
    public ValueTask<IReadOnlyDictionary<XName, XElement>> GetPropertiesAsync(
        string path, CancellationToken cancellationToken) =>
        ValueTask.FromResult<IReadOnlyDictionary<XName, XElement>>(
            properties.TryGetValue(path, out var values)
                ? values.Where(p => p.Key.Namespace != Dav).ToDictionary(p => p.Key, p => new XElement(p.Value))
                : new Dictionary<XName, XElement>());

    /// <inheritdoc/>
    public async ValueTask SetPropertiesAsync(string path, IReadOnlyDictionary<XName, XElement> values,
        CancellationToken cancellationToken)
    {
        var updated = new Dictionary<string, Dictionary<XName, XElement>>(properties, PathComparer);
        var merged = properties.TryGetValue(path, out var previous)
            ? previous.Where(p => p.Key.Namespace == Dav).ToDictionary(p => p.Key, p => p.Value) : [];
        foreach (var value in values)
            merged[value.Key] = new XElement(value.Value);
        if (merged.Count == 0)
            updated.Remove(path);
        else
            updated[path] = merged;
        await PersistPropertiesAsync(updated, cancellationToken);
    }

    private async ValueTask PersistPropertiesAsync(Dictionary<string, Dictionary<XName, XElement>> updated,
        CancellationToken cancellationToken)
    {
        var document = new XDocument(new XElement("properties", updated.Select(resource =>
            new XElement("resource", new XAttribute("path", resource.Key),
                resource.Value.Values.Select(value => new XElement(value))))));
        var temporary = Path.Combine(metadata, $"properties-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 81920, FileOptions.Asynchronous))
            {
                await document.SaveAsync(stream, SaveOptions.DisableFormatting, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, propertyFile, true);
            properties = updated;
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    private Dictionary<string, Dictionary<XName, XElement>> ReadProperties()
    {
        var result = new Dictionary<string, Dictionary<XName, XElement>>(PathComparer);
        if (!File.Exists(propertyFile))
            return result;
        using var reader = XmlReader.Create(propertyFile, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null
        });
        var document = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
        if (document.Root?.Name != "properties")
            throw new InvalidDataException("Invalid WebDAV property metadata.");
        foreach (var resource in document.Root.Elements("resource"))
        {
            var path = resource.Attribute("path")?.Value ??
                throw new InvalidDataException("Property metadata is missing its resource path.");
            result.Add(WebdavPath.Normalize(path), resource.Elements().ToDictionary(p => p.Name, p => new XElement(p)));
        }
        return result;
    }

    private string Resolve(string path)
    {
        path = WebdavPath.Normalize(path);
        if (OperatingSystem.IsWindows() && path.Split('/').Any(s =>
                IsDeviceName(s.Split('.')[0])))
            throw new WebdavException(400, "Windows device names cannot be used as resource names.");
        var physical = path == "/" ? root : Path.Combine(root, path[1..].Replace('/', Path.DirectorySeparatorChar));
        EnsureNoLinks(physical);
        return physical;
    }

    private static bool IsDeviceName(string name) =>
        new[] { "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$" }.Contains(name, StringComparer.OrdinalIgnoreCase) ||
        name.Length == 4 && (name.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
        "123456789\u00b9\u00b2\u00b3".Contains(name[3]);

    private bool ContainsDirectory(string parent, string child) =>
        PathComparer.Equals(parent, child) || child.StartsWith(
            Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static void EnsureNoLinks(string path)
    {
        for (var current = new FileInfo(path) as FileSystemInfo; current is not null;
             current = Directory.GetParent(current.FullName))
            if (current.LinkTarget is not null ||
                current.Exists && (current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new WebdavException(403, "Symbolic links and reparse points are not served.");
    }

    private static FileStream OpenFile(string physical) =>
        new(physical, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
}
