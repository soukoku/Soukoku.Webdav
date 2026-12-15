namespace Soukoku.Webdav;

public sealed class WebdavException(int statusCode, string message, string? condition = null,
    string? resourcePath = null)
    : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public string? Condition { get; } = condition;
    public string? ResourcePath { get; } = resourcePath;
}
