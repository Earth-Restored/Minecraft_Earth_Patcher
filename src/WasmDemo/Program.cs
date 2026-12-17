using MCEPatcher.Core;
using Microsoft.AspNetCore.StaticFiles;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseStaticWebAssets();
builder.Services.AddHttpClient();

var app = builder.Build();

byte[]? cachedArCoreBytes = null;
var arCoreLock = new SemaphoreSlim(1, 1);

// Same-origin cached ARCore .aar endpoint (avoids CORS on dl.google.com).
// Consumers of MCEPatcher.Blazor can expose an endpoint like this or supply any Stream provider.
app.MapGet("/api/arcore.aar", async (IHttpClientFactory httpFactory, CancellationToken cancellationToken) =>
{
    if (cachedArCoreBytes is null)
    {
        await arCoreLock.WaitAsync(cancellationToken);
        try
        {
            if (cachedArCoreBytes is null)
            {
                using var http = httpFactory.CreateClient();
                cachedArCoreBytes = await http.GetByteArrayAsync(ArCoreUpdater.DownloadUrl, cancellationToken);
            }
        }
        finally
        {
            arCoreLock.Release();
        }
    }

    return Results.File(cachedArCoreBytes, "application/octet-stream", "core-arcore.aar");
});

var contentTypeProvider = new FileExtensionContentTypeProvider();
contentTypeProvider.Mappings[".jar"] = "application/java-archive";

app.UseBlazorFrameworkFiles();
app.UseStaticFiles(new StaticFileOptions
{
    ContentTypeProvider = contentTypeProvider,
    OnPrepareResponse = responseContext =>
    {
        if (app.Environment.IsDevelopment())
        {
            responseContext.Context.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
        }
    }
});
app.MapFallbackToFile("index.html");

app.Run();
