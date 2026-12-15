namespace Soukoku.Webdav;

/// <summary>Reports a failure that the engine can translate into a WebDAV error response.</summary>
/// <param name="statusCode">The HTTP error status code to return.</param>
/// <param name="message">A diagnostic message for server logs; it is not included in the DAV XML response.</param>
/// <param name="condition">An optional DAV error element's local name, such as <c>no-conflicting-lock</c>.</param>
/// <param name="resourcePath">An optional normalized, mount-relative path associated with the condition.</param>
public sealed class WebdavException(int statusCode, string message, string? condition = null,
    string? resourcePath = null)
    : Exception(message)
{
    /// <summary>Gets the HTTP error status code.</summary>
    public int StatusCode { get; } = statusCode;
    /// <summary>Gets the error element's local name in the <c>DAV:</c> namespace, or null.</summary>
    public string? Condition { get; } = condition;
    /// <summary>Gets the mount-relative path to render as an href inside the error condition, or null.</summary>
    public string? ResourcePath { get; } = resourcePath;
}
