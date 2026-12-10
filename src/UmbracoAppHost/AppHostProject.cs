using AurorisNet.AppBlocks.Attachments;
using AurorisNet.AppBlocks.Connections;
using AurorisNet.AppBlocks.Databases;

namespace UmbracoAppHost;

/// <summary>
/// Where a host's own files are: its committed uSync export, its schema scripts and anything else its <c>Program.cs</c>
/// names by path. That is the content root unless <c>UmbracoAppHost:ProjectRoot</c> names another folder, as a test
/// site does: it keeps its content root in a temporary folder and points this setting at the host project.
/// </summary>
public static class AppHostProject
{
    public const string RootSetting = "UmbracoAppHost:ProjectRoot";

    /// <summary>The project folder as an absolute path; a relative setting is relative to the content root.</summary>
    public static string Root(IConfiguration configuration, string contentRoot)
        => configuration[RootSetting] is { Length: > 0 } setting ? Path.GetFullPath(setting, contentRoot) : contentRoot;

    /// <summary>The host's project folder, such as <c>Path.Combine(builder.ProjectRoot(), "Schema")</c> for its schema scripts.</summary>
    public static string ProjectRoot(this WebApplicationBuilder builder) => Root(builder.Configuration, builder.Environment.ContentRootPath);

    /// <summary>The connection a site's <c>Schema</c> folder applies to, set beside the connection strings; <c>AppBlocksDb</c> without it.</summary>
    public const string SchemaConnectionSetting = "UmbracoAppHost:SchemaConnection";

    /// <summary>The connection <see cref="SiteSchema"/> applies to.</summary>
    public static string SchemaConnection(IConfiguration configuration)
        => configuration[SchemaConnectionSetting]?.Trim() is { Length: > 0 } name ? name : ConnectionCatalog.ApplicationConnection;

    /// <summary>
    /// The schema of the site's application database from its project folder, or null without a <c>Schema</c> folder: the tables of
    /// <c>Schema/&lt;dialect&gt;/</c>, after AppBlocks' attachment tables, and the views and triggers of <c>Schema/Views/&lt;dialect&gt;/</c>,
    /// after both, since they may read either.
    /// </summary>
    public static ApplicationSchema? SiteSchema(string projectRoot)
    {
        var folder = Path.Combine(projectRoot, "Schema");
        if (!Directory.Exists(folder)) return null;
        var tables = ApplicationSchema.FromDirectory(folder);
        var views = Path.Combine(folder, "Views");
        return Directory.Exists(views)
            ? ApplicationSchema.FromDirectory(views).DependsOn(tables).DependsOn(AttachmentStore.Schema)
            : tables.DependsOn(AttachmentStore.Schema);
    }
}
