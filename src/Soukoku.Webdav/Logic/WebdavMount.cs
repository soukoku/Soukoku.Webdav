namespace Soukoku.Webdav;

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
