namespace Soukoku.Webdav;

public sealed record WebdavAccess(IWebdavStore Store, string Path, WebdavOperation Operation);
