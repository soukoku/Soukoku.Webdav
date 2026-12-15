using System.Security.Claims;

namespace Soukoku.Webdav;

internal static class WebdavPath
{
    public static string Normalize(string path)
    {
        if (path.Length == 0 || path == "/")
            return "/";
        if (!path.StartsWith('/') || path.Contains('\\') || path.Contains('\0'))
            throw new WebdavException(400, "Invalid resource path.");
        var segments = path.TrimEnd('/').Split('/').Skip(1).ToArray();
        if (segments.Any(s => s.Length == 0 || s is "." or ".." || s.Contains(':') ||
                s.EndsWith(' ') || s.EndsWith('.') || s.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            throw new WebdavException(400, "Invalid resource path.");
        return "/" + string.Join('/', segments);
    }

    public static string Parent(string path) => path[..Math.Max(1, path.LastIndexOf('/'))];

    public static bool IsWithin(string path, string root, StringComparer comparer) =>
        comparer.Equals(path, root) || path.Length > root.Length &&
        comparer.Equals(path[..(root == "/" ? 1 : root.Length + 1)], root == "/" ? "/" : root + "/");

    public static string Principal(ClaimsPrincipal user) =>
        user.FindFirst(ClaimTypes.NameIdentifier)?.Value is { } id
            ? $"{user.Identity?.AuthenticationType}:{user.FindFirst(ClaimTypes.NameIdentifier)?.Issuer}:{id}"
            : user.Identity?.IsAuthenticated == true && user.Identity.Name is { } name
                ? $"{user.Identity.AuthenticationType}:{name}"
                : user.Identity?.IsAuthenticated == true
                    ? throw new WebdavException(403, "Lock ownership requires a stable user identifier.")
                    : "anonymous";
}
