using Webapp;

namespace Soukoku.Webdav.Tests;

public sealed class DemoContentSeederTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), $"webdav-demo-{Guid.NewGuid():N}");
    private static readonly string[] Documents =
    [
        Path.Combine("Documents", "Meeting notes.docx"),
        Path.Combine("Documents", "Review guide.pdf"),
        Path.Combine("Data", "inventory.xlsx"),
        Path.Combine("Presentations", "Project overview.pptx")
    ];

    [Fact]
    public void Fresh_seed_preserves_existing_files_and_does_not_restore_deletions()
    {
        var (demo, content, metadata) = Prepare();
        Write(content, Documents[0], "existing");

        DemoContentSeeder.Seed(demo, content, metadata);

        Assert.Equal("existing", File.ReadAllText(Path.Combine(content, Documents[0])));
        Assert.All(Documents.Skip(1), path => Assert.Equal("sample", File.ReadAllText(Path.Combine(content, path))));
        File.Delete(Path.Combine(content, Documents[1]));
        File.WriteAllText(Path.Combine(content, Documents[2]), "edited");

        DemoContentSeeder.Seed(demo, content, metadata);

        Assert.False(File.Exists(Path.Combine(content, Documents[1])));
        Assert.Equal("edited", File.ReadAllText(Path.Combine(content, Documents[2])));
    }

    [Fact]
    public void Existing_demo_receives_new_documents_once_without_replacing_user_content()
    {
        var (demo, content, metadata) = Prepare();
        Write(metadata, "demo-content.seeded", "original marker");
        Write(content, "Welcome.txt", "user edit");
        Write(content, Documents[2], "existing workbook");

        DemoContentSeeder.Seed(demo, content, metadata);

        Assert.Equal("user edit", File.ReadAllText(Path.Combine(content, "Welcome.txt")));
        Assert.Equal("existing workbook", File.ReadAllText(Path.Combine(content, Documents[2])));
        Assert.All(Documents.Where(path => path != Documents[2]),
            path => Assert.Equal("sample", File.ReadAllText(Path.Combine(content, path))));
        File.Delete(Path.Combine(content, Documents[1]));

        DemoContentSeeder.Seed(demo, content, metadata);

        Assert.False(File.Exists(Path.Combine(content, Documents[1])));
    }

    [Fact]
    public void Failed_upgrade_can_be_retried_without_overwriting_copied_files()
    {
        var (demo, content, metadata) = Prepare();
        Write(metadata, "demo-content.seeded", "original marker");
        File.Delete(Path.Combine(demo, Documents[1]));

        Assert.Throws<FileNotFoundException>(() => DemoContentSeeder.Seed(demo, content, metadata));
        Assert.False(File.Exists(Path.Combine(metadata, "demo-documents.seeded")));
        File.WriteAllText(Path.Combine(content, Documents[0]), "edited after failure");
        Write(demo, Documents[1], "sample");

        DemoContentSeeder.Seed(demo, content, metadata);

        Assert.Equal("edited after failure", File.ReadAllText(Path.Combine(content, Documents[0])));
        Assert.Equal("sample", File.ReadAllText(Path.Combine(content, Documents[1])));
        Assert.True(File.Exists(Path.Combine(metadata, "demo-documents.seeded")));
    }

    private (string Demo, string Content, string Metadata) Prepare()
    {
        var demo = Path.Combine(root, "demo");
        var content = Path.Combine(root, "content");
        var metadata = Path.Combine(root, "metadata");
        Write(demo, "Welcome.txt", "welcome");
        foreach (var path in Documents)
            Write(demo, path, "sample");
        return (demo, content, metadata);
    }

    private static void Write(string directory, string relativePath, string text)
    {
        var path = Path.Combine(directory, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    public void Dispose()
    {
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
    }
}
