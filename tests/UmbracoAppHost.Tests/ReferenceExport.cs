using Microsoft.Extensions.Logging.Abstractions;
using UmbracoAppHost.Hosting;

[assembly: AssemblyFixture(typeof(UmbracoAppHost.Tests.ReferenceExport))]

namespace UmbracoAppHost.Tests;

/// <summary>The enabled features' working export, materialized once per test run.</summary>
public sealed class ReferenceExport : IDisposable
{
    private static readonly Lazy<DirectoryInfo> folder = new(() =>
    {
        var destination = Directory.CreateTempSubdirectory("apphost-reference-export-");
        USyncFiles.EnsureWorkingCopy(ReferenceFoundation.Libraries, destination.FullName, null, NullLogger.Instance);
        return destination;
    });

    internal static string Root => folder.Value.FullName;
    public void Dispose()
    {
        if (folder.IsValueCreated) folder.Value.Delete(recursive: true);
    }
}
