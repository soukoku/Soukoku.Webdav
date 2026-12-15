namespace Soukoku.Webdav;

public interface IWebdavCoordinator
{
    ValueTask<IAsyncDisposable> EnterAsync(CancellationToken cancellationToken);
}
