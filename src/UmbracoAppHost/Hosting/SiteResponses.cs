using System.Text.Encodings.Web;
using AurorisNet.Umbraco.ApplicationVirtualPathFix;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.Extensions.FileProviders;

namespace UmbracoAppHost.Hosting;

/// <summary>What the host adds around Umbraco's own responses: a page for a failed request, and compression and lifetimes for static files.</summary>
internal static class SiteResponses
{
    /// <summary>A file of this name in the web root, which a theme can ship, replaces the built-in page. <c>{base}</c> in it becomes the site's path.</summary>
    internal const string ErrorFile = "error-500.html";

    private const string ErrorHtml = """
        <!doctype html>
        <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
        <title>Something went wrong / Une erreur s’est produite</title>
        <style>body{font:1rem/1.55 system-ui,sans-serif;max-width:40rem;margin:10vh auto;padding:0 1.5rem;color:#202631}h1{font-size:1.75rem;margin-bottom:.5rem}section+section{margin-top:2rem;padding-top:1.5rem;border-top:1px solid #d7dde6}</style>
        </head><body><main>
        <section lang="en"><h1>Something went wrong</h1><p>Try again in a few minutes, or go to the <a href="{base}/">home page</a>.</p></section>
        <section lang="fr"><h1>Une erreur s’est produite</h1><p>Réessayez dans quelques minutes ou retournez à la <a href="{base}/">page d’accueil</a>.</p></section>
        </main></body></html>
        """;

    private static readonly HashSet<string> StaticText = new(StringComparer.OrdinalIgnoreCase) { ".css", ".js", ".mjs", ".svg", ".json", ".map", ".xml", ".txt", ".ttf", ".otf", ".ico" };

    internal static void AddServices(IServiceCollection services) => services.AddResponseCompression(options =>
    {
        // Only files every visitor gets alike are compressed (see Use), so a compressed size reveals nothing about a page over HTTPS.
        options.EnableForHttps = true;
        options.MimeTypes = [.. ResponseCompressionDefaults.MimeTypes, "image/svg+xml", "font/ttf", "font/otf", "image/x-icon", "text/javascript", "application/manifest+json"];
    });

    internal static void Use(WebApplication app)
    {
        // Development has the framework's own page, with the error in it.
        if (!app.Environment.IsDevelopment())
            app.UseExceptionHandler(new ExceptionHandlerOptions { ExceptionHandler = WriteErrorAsync });
        app.UseWhen(IsStaticText, branch => branch.UseResponseCompression());
        app.Use((context, next) =>
        {
            if (IsVersioned(context.Request))
                context.Response.OnStarting(() =>
                {
                    // A file is served with no-cache where its address could hold another version tomorrow, which this one cannot.
                    if (context.Response.StatusCode is StatusCodes.Status200OK or StatusCodes.Status304NotModified && (string?)context.Response.Headers.CacheControl is null or "no-cache")
                        context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
                    return Task.CompletedTask;
                });
            return next(context);
        });
    }

    private static bool IsStaticText(HttpContext context)
        => HttpMethods.IsGet(context.Request.Method) && StaticText.Contains(Path.GetExtension(context.Request.Path.Value ?? ""));

    /// <summary>A file whose address carries a hash of its content, as <c>asp-append-version</c> writes it, never changes at that address.</summary>
    private static bool IsVersioned(HttpRequest request)
        => request.Query.TryGetValue("v", out var version) && version.ToString().Length >= 20 && (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method))
            && Path.HasExtension(request.Path.Value) && !request.Path.StartsWithSegments("/media") && !request.Path.StartsWithSegments("/umbraco");

    private static async Task WriteErrorAsync(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        // A script or an API client gets the status alone.
        if (!context.Request.Headers.Accept.Any(value => value?.Contains("text/html", StringComparison.OrdinalIgnoreCase) == true)) return;
        var html = ErrorHtml;
        try
        {
            if (context.RequestServices.GetRequiredService<IWebHostEnvironment>().WebRootFileProvider.GetFileInfo(ErrorFile) is { Exists: true, IsDirectory: false } file)
            {
                using var reader = new StreamReader(file.CreateReadStream());
                html = await reader.ReadToEndAsync(context.RequestAborted);
            }
        }
        catch (IOException) { }
        context.Response.ContentType = "text/html; charset=utf-8";
        // A failure leaves the part of the pipeline that takes a configured virtual path off the address.
        var path = context.Request.PathBase.HasValue ? context.Request.PathBase
            : new PathString("/" + context.RequestServices.GetRequiredService<IConfiguration>()[VirtualPathHosting.SettingKey]?.Trim('~', '/')).Value is { Length: > 1 } configured ? new PathString(configured) : default;
        await context.Response.WriteAsync(html.Replace("{base}", HtmlEncoder.Default.Encode(path.ToUriComponent())), context.RequestAborted);
    }
}
