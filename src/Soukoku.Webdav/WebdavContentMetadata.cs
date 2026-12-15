namespace Soukoku.Webdav;

/// <summary>Stores file content headers alongside resource data.</summary>
/// <param name="ContentType">
/// The Content-Type header value, or null to leave it unspecified and let the engine infer a response type.
/// </param>
/// <param name="ContentLanguage">The Content-Language header value, or null when unspecified.</param>
/// <remarks>When passed to <see cref="IWebdavStore.PutAsync"/>, null fields clear previously stored values.</remarks>
public sealed record WebdavContentMetadata(string? ContentType = null, string? ContentLanguage = null);
