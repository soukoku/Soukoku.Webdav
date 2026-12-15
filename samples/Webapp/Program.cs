
using Soukoku.Webdav;

namespace Webapp;

public class Program
{
    public static void Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        var documentsPath = Path.Combine(builder.Environment.ContentRootPath, "App_Data", "Documents");
        var metadataPath = Path.Combine(builder.Environment.ContentRootPath, "App_Data", "WebdavMetadata");
        var seedMarker = Path.Combine(metadataPath, "demo-content.seeded");
        if (!File.Exists(seedMarker))
        {
            var demoPath = Path.Combine(builder.Environment.ContentRootPath, "DemoFiles");
            foreach (var source in Directory.EnumerateFiles(demoPath, "*", SearchOption.AllDirectories))
            {
                var destination = Path.Combine(documentsPath, Path.GetRelativePath(demoPath, source));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                if (!File.Exists(destination))
                    File.Copy(source, destination);
            }
            Directory.CreateDirectory(metadataPath);
            File.WriteAllText(seedMarker, "Demo content initialized.");
        }

        // Add services to the container.
        builder.Services.AddWebdav().AddPhysicalFileSystem(options =>
        {
            options.RootPath = documentsPath;
            options.MetadataPath = metadataPath;
        });

        builder.Services.AddControllers();
        // Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
        builder.Services.AddOpenApi();

        var app = builder.Build();

        // Configure the HTTP request pipeline.
        if (app.Environment.IsDevelopment())
        {
            app.MapOpenApi();
        }

        app.UseHttpsRedirection();

        app.UseAuthorization();

        // Local demonstration only; production hosts should require an authoring policy.
        app.MapWebdav("/dav").AllowAnonymous();
        app.MapControllers();

        app.Run();
    }
}
