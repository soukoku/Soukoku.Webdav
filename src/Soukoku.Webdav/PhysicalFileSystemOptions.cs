namespace Soukoku.Webdav;

/// <summary>Configures separate content and property-metadata directories for a physical store.</summary>
/// <remarks>
/// Both paths must be absolute, must not overlap each other or another registered physical store's
/// directories, and must not traverse symbolic links or reparse points. Missing directories are created.
/// </remarks>
public sealed class PhysicalFileSystemOptions
{
    /// <summary>Gets or sets the absolute directory exposed as the mount's root collection.</summary>
    public string RootPath { get; set; } = "";
    /// <summary>Gets or sets the absolute, non-served directory holding persistent XML property metadata.</summary>
    /// <remarks>Keep this directory private to the application and include it in backups with the content.</remarks>
    public string MetadataPath { get; set; } = "";
}
