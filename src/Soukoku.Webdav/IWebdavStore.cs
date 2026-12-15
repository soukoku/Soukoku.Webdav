using System.Xml.Linq;

namespace Soukoku.Webdav;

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
