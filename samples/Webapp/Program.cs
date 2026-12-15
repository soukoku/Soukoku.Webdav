
using Soukoku.Webdav;

namespace Webapp;

public class Program
{
    public static void Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        // Add services to the container.
        builder.Services.AddWebdav().AddPhysicalFileSystem(options =>
        {
            options.RootPath = Path.Combine(builder.Environment.ContentRootPath, "App_Data", "Documents");
            options.MetadataPath = Path.Combine(builder.Environment.ContentRootPath, "App_Data", "WebdavMetadata");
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
