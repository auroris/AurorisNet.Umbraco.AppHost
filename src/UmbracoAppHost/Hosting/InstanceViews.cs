using Microsoft.Extensions.FileProviders;
using CmsEnvironment = Umbraco.Cms.Core.Hosting.IHostingEnvironment;

namespace UmbracoAppHost.Hosting;

/// <summary>The Razor file provider and Umbraco's template store share an instance-owned Views directory.</summary>
internal sealed class InstanceViews : IDisposable
{
    private readonly IWebHostEnvironment web;
    private readonly Lazy<PhysicalFileProvider> provider;
    public string Root { get; }
    public IFileProvider Files => provider.Value;

    public InstanceViews(IConfiguration configuration, IWebHostEnvironment web)
    {
        this.web = web;
        Root = Path.Combine(InstanceConfiguration.ResolveInstanceRoot(configuration["InstanceRoot"], web.ContentRootPath), "data", "templates");
        provider = new(() => new PhysicalFileProvider(Directory.CreateDirectory(Root).FullName));
    }

    public void Dispose()
    {
        if (provider.IsValueCreated) provider.Value.Dispose();
    }

    public string Map(string physical)
    {
        var relative = Path.GetRelativePath(Path.Combine(web.ContentRootPath, "Views"), physical);
        return Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            ? physical : Path.GetFullPath(relative, Path.Combine(Root, "Views"));
    }
}

// FileSystems uses the CMS hosting environment to construct Umbraco's own physical and shadow file systems.
internal sealed class TemplateHostingEnvironment(CmsEnvironment native, InstanceViews views) : CmsEnvironment
{
    public string? SiteName => native.SiteName;
    [Obsolete("Use IApplicationDiscriminator.Discriminator instead.")]
    public string ApplicationId => native.ApplicationId;
    public string ApplicationPhysicalPath => native.ApplicationPhysicalPath;
    public string ApplicationVirtualPath => native.ApplicationVirtualPath;
    public string LocalTempPath => native.LocalTempPath;
    public string TemporaryFileUploadPath => native.TemporaryFileUploadPath;
    public bool IsDebugMode => native.IsDebugMode;
    public bool IsHosted => native.IsHosted;
    public Uri? ApplicationMainUrl => native.ApplicationMainUrl;
    [Obsolete("Use IWebHostEnvironment.MapPathWebRoot instead.")]
    public string MapPathWebRoot(string path) => native.MapPathWebRoot(path);
    [Obsolete("Use IWebHostEnvironment.MapPathContentRoot instead.")]
    public string MapPathContentRoot(string path) => views.Map(native.MapPathContentRoot(path));
    public string ToAbsolute(string virtualPath) => native.ToAbsolute(virtualPath);
    public void EnsureApplicationMainUrl(Uri? currentApplicationUrl) => native.EnsureApplicationMainUrl(currentApplicationUrl);
}
