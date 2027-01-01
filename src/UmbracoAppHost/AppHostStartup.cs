using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Server.IIS;
using UmbracoAppHost.Hosting;

namespace UmbracoAppHost;

public static class AppHostStartup
{
    /// <summary>Starts a managed site, serving a standalone diagnostic page if setup or pre-boot checks fail.</summary>
    public static async Task RunAsync<THost>(string[] args, CancellationToken cancellationToken = default)
        where THost : IUmbracoAppHost
    {
        if (SiteBackup.Run(args, Console.Out, Console.Error) is { } exitCode)
        {
            Environment.ExitCode = exitCode;
            return;
        }
        WebApplicationBuilder? builder = null;
        AppHostInstance? instance = null;
        WebApplication? app = null;
        var report = new AppHostStartupReport();
        try
        {
            try
            {
                builder = WebApplication.CreateBuilder(args);
                UmbracoAppHostExtensions.AddManagedSite<THost>(builder, null, out instance, report);
                app = builder.Build();
                using var registration = cancellationToken.Register(app.Lifetime.StopApplication);
                await app.UseUmbracoAppHostAsync<THost>();
                var runtime = app.Services.GetRequiredService<Umbraco.Cms.Core.Services.IRuntimeState>();
                if (runtime.Level == Umbraco.Cms.Core.RuntimeLevel.BootFailed)
                {
                    if (app.Services.GetService<ReinstallUpgrade>()?.Closed == true)
                    {
                        const string description = "This site's upgrade by reinstall failed.";
                        throw new StartupFailure(new(description, "Read the site log, correct the cause, then restart the site to repeat the upgrade. To go back instead, restore the pre-upgrade backups of the database and the site folder."), description, runtime.BootFailedException);
                    }
                    throw new InvalidOperationException("Umbraco reported a boot failure.", runtime.BootFailedException);
                }
            }
            catch (Exception error) when (error is not (OperationCanceledException or HostAbortedException)
                && !cancellationToken.IsCancellationRequested)
            {
                if (app is null || error is StartupFailure) instance?.Dispose();
                // Disposing an in-process IIS server stops native callbacks for the worker.
                // Keep the unstarted host alive until the independent responder has finished.
                await ServeFailureAsync(builder, args, report, error, app is null, cancellationToken);
                return;
            }
            await app.StartAsync(cancellationToken);
            await app.WaitForShutdownAsync(cancellationToken);
        }
        finally
        {
            if (app is not null) await app.DisposeAsync();
            instance?.Dispose();
        }
    }

    private static async Task ServeFailureAsync(WebApplicationBuilder? original, string[] args, AppHostStartupReport report,
        Exception error, bool setupIncomplete, CancellationToken token)
    {
        var referenceId = Convert.ToHexString(RandomNumberGenerator.GetBytes(3));
        var occurredUtc = DateTimeOffset.UtcNow;
        IReadOnlyList<AppHostStartupProblem> problems = error is StartupFailure failure ? failure.Problems
            : [original is null && error is InvalidDataException
                ? DescribeInvalidAppSettings(error)
                : new AppHostStartupProblem("The site failed during startup.", "Check the host log for the failed operation, correct the problem, then restart the site.")];

        // Avoid loading a broken settings file or starting any services registered by Umbraco or the site.
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { ContentRootPath = original?.Environment.ContentRootPath });
        builder.Configuration.AddEnvironmentVariables("ASPNETCORE_").AddEnvironmentVariables("DOTNET_")
            .AddEnvironmentVariables().AddCommandLine(args);
        if (original is not null) builder.Configuration.AddConfiguration(original.Configuration);
        builder.WebHost.UseKestrel(options => options.Configure(builder.Configuration.GetSection("Kestrel"), reloadOnChange: false))
            .UseIIS().UseIISIntegration();
        builder.Services.AddRoutingCore();
        builder.Host.UseConsoleLifetime();
        builder.Logging.AddSimpleConsole();
        if (OperatingSystem.IsWindows()) builder.Logging.AddEventLog();
        await using var diagnostic = builder.Build();
        diagnostic.Logger.LogError(error, "AppHost startup stopped (Ref {ReferenceId})", referenceId);
        var iis = OperatingSystem.IsWindows()
            ? diagnostic.Services.GetRequiredService<IServer>().Features.Get<IIISEnvironmentFeature>()
            : null;
        if (setupIncomplete && OperatingSystem.IsWindows() && iis is not null)
            SiteHosting.CheckProfile(iis.AppPoolId, report, diagnostic.Logger);
        var allProblems = new List<AppHostStartupProblem>(problems.Concat(report.Problems).Distinct());
        WriteLocalDiagnosticReport(original, builder, iis, referenceId, occurredUtc, allProblems, report.Advisories, error);
        var advice = report.Advisories.Count > 0 ? $"<h2>Also check</h2>{RenderSteps(report.Advisories)}" : "";
        var remaining = setupIncomplete ? "<p>AppHost could not finish loading this installation. Restart after the repairs below to check its remaining requirements.</p>" : "";
        var html = $$"""
            <!doctype html>
            <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
            <title>Site startup stopped</title>
            <style>body{font:1rem/1.55 system-ui,sans-serif;max-width:44rem;margin:6vh auto;padding:0 1.5rem;color:#202631}h1{font-size:2rem}li{margin:1.25rem 0}li p{margin:.25rem 0;white-space:pre-wrap;overflow-wrap:anywhere}.meta{margin-top:2rem;padding-top:1rem;border-top:1px solid #d7dde6;font-size:.875rem;color:#526072}</style>
            </head><body><main><h1>Site startup stopped</h1>
            {{remaining}}<h2>How to fix it</h2>{{RenderSteps(allProblems)}}{{advice}}
            <p>After making these changes, restart the site. In IIS Manager, stop its application pool, wait for the worker to exit, then start the pool. Refresh this page to check again.</p>
            <p class="meta">Reference: {{occurredUtc:yyyy-MM-dd HH:mm:ss}} UTC &middot; ID {{referenceId}} (logged in Event Viewer / host log and .apphost/last-startup-failure.txt when writable).</p>
            </main></body></html>
            """;
        diagnostic.Run(context =>
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            context.Response.Headers.CacheControl = "no-store";
            context.Response.ContentType = "text/html; charset=utf-8";
            return HttpMethods.IsHead(context.Request.Method) ? Task.CompletedTask : context.Response.WriteAsync(html);
        });
        await diagnostic.StartAsync(token);
        await diagnostic.WaitForShutdownAsync(token);
    }

    internal static AppHostStartupProblem DescribeInvalidAppSettings(Exception error)
    {
        var match = Regex.Match(error.Message, @"\b(appsettings(?:\.[A-Za-z0-9_-]+)?\.json)\b", RegexOptions.IgnoreCase);
        var line = InstanceConfiguration.FindJsonLine(error);
        var fileDetail = match.Success
            ? line is > 0 ? $" ({match.Groups[1].Value}, near line {line})" : $" ({match.Groups[1].Value})"
            : line is > 0 ? $" (near line {line})" : "";
        return new AppHostStartupProblem("The application settings could not be loaded.",
            $"Check the site's appsettings JSON files{fileDetail} for invalid JSON (for example, an unescaped backslash in a path or connection string) or duplicate settings, then restart the site.");
    }

    private static void WriteLocalDiagnosticReport(WebApplicationBuilder? original, WebApplicationBuilder fallback,
        IIISEnvironmentFeature? iis, string referenceId, DateTimeOffset occurredUtc,
        IReadOnlyList<AppHostStartupProblem> problems, IReadOnlyList<AppHostStartupProblem> advisories, Exception error)
    {
        try
        {
            var contentRoot = original?.Environment.ContentRootPath ?? fallback.Environment.ContentRootPath;
            if (string.IsNullOrWhiteSpace(contentRoot)) return;
            var configured = original?.Configuration["InstanceRoot"] ?? fallback.Configuration["InstanceRoot"];
            var instanceRoot = InstanceConfiguration.ResolveInstanceRoot(configured, contentRoot);
            var state = Path.Combine(instanceRoot, ".apphost");
            if (!Directory.Exists(state)) return;
            var sb = new StringBuilder();
            sb.AppendLine($"AppHost Startup Diagnostic Report");
            sb.AppendLine($"Reference ID : {referenceId}");
            sb.AppendLine($"Timestamp UTC: {occurredUtc:yyyy-MM-dd HH:mm:ss} UTC");
            sb.AppendLine($"Content Root : {contentRoot}");
            sb.AppendLine($"Instance Root: {instanceRoot}");
            if (iis is not null)
            {
                sb.AppendLine($"IIS App Pool : {iis.AppPoolId} (Identity: IIS AppPool\\{iis.AppPoolId})");
                sb.AppendLine($"IIS App Path : {iis.ApplicationVirtualPath}");
            }
            sb.AppendLine();
            sb.AppendLine("Problems:");
            for (var i = 0; i < problems.Count; i++)
            {
                sb.AppendLine($"  {i + 1}. {problems[i].Description}");
                sb.AppendLine($"     {problems[i].Remedy}");
            }
            if (advisories.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Advisories:");
                for (var i = 0; i < advisories.Count; i++)
                {
                    sb.AppendLine($"  {i + 1}. {advisories[i].Description}");
                    sb.AppendLine($"     {advisories[i].Remedy}");
                }
            }
            if (iis is not null)
            {
                var identity = $"IIS AppPool\\{iis.AppPoolId}";
                sb.AppendLine();
                sb.AppendLine("Quick IIS Permission Commands (run elevated if storage/key access failed):");
                foreach (var folder in new[] { Path.Combine(instanceRoot, "data"), Path.Combine(instanceRoot, "media"),
                    Path.Combine(instanceRoot, "uSync"), state, Path.Combine(contentRoot, "umbraco") })
                    sb.AppendLine($"  icacls \"{folder}\" /grant \"{identity}:(OI)(CI)M\" /T");
            }
            sb.AppendLine();
            sb.AppendLine($"Exception: {error.GetType().FullName}: {error.Message}");
            File.WriteAllText(Path.Combine(state, "last-startup-failure.txt"), sb.ToString());
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static string RenderSteps(IReadOnlyList<AppHostStartupProblem> problems)
        => "<ol>" + string.Concat(problems.Distinct().Select(p =>
            $"<li><strong>{HtmlEncoder.Default.Encode(p.Description)}</strong><p>{HtmlEncoder.Default.Encode(p.Remedy)}</p></li>")) + "</ol>";
}
