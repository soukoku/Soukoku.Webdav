namespace Webapp;

internal static class DemoContentSeeder
{
    public static void Seed(string demoPath, string documentsPath, string metadataPath)
    {
        void CopyDemoFile(string relativePath)
        {
            var destination = Path.Combine(documentsPath, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            if (!File.Exists(destination))
                File.Copy(Path.Combine(demoPath, relativePath), destination);
        }

        var seedMarker = Path.Combine(metadataPath, "demo-content.seeded");
        if (!File.Exists(seedMarker))
        {
            foreach (var source in Directory.EnumerateFiles(demoPath, "*", SearchOption.AllDirectories))
                CopyDemoFile(Path.GetRelativePath(demoPath, source));
            Directory.CreateDirectory(metadataPath);
            File.WriteAllText(seedMarker, "Demo content initialized.");
        }

        var documentSeedMarker = Path.Combine(metadataPath, "demo-documents.seeded");
        if (!File.Exists(documentSeedMarker))
        {
            foreach (var path in new[]
            {
                Path.Combine("Documents", "Meeting notes.docx"),
                Path.Combine("Documents", "Review guide.pdf"),
                Path.Combine("Data", "inventory.xlsx"),
                Path.Combine("Presentations", "Project overview.pptx")
            })
                CopyDemoFile(path);
            Directory.CreateDirectory(metadataPath);
            File.WriteAllText(documentSeedMarker, "Demo documents initialized.");
        }
    }
}
