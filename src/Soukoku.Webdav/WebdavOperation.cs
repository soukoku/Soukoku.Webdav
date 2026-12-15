namespace Soukoku.Webdav;

/// <summary>Identifies a resource permission checked by <see cref="IWebdavAuthorizer"/>.</summary>
/// <remarks>These are permissions, not HTTP verbs; one request can require several of them.</remarks>
public enum WebdavOperation
{
    /// <summary>Read file content, including as a COPY source.</summary>
    Read,
    /// <summary>Write file content or change a collection's membership.</summary>
    Write,
    /// <summary>Create a resource, including replacing a COPY/MOVE destination.</summary>
    Create,
    /// <summary>Remove a resource, including a MOVE source or an overwritten destination.</summary>
    Delete,
    /// <summary>Read resource properties or capabilities, including PROPFIND and OPTIONS.</summary>
    ReadProperties,
    /// <summary>Change dead properties, including those written to a COPY destination.</summary>
    WriteProperties,
    /// <summary>Acquire, refresh, or release a write lock.</summary>
    Lock
}
