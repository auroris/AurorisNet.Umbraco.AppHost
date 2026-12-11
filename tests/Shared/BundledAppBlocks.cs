using System.Reflection;
using AurorisNet.AppBlocks;
using UmbracoAppHost.Themes;

namespace UmbracoAppHost.Testing;

/// <summary>
/// The AppBlocks packages referenced by the host and exercised by the reference site.
/// </summary>
internal static class BundledAppBlocks
{
    /// <summary>The assembly name of each bundled project, in the order the project file lists them.</summary>
    internal static readonly string[] Names = ["AppBlocks", "AppBlocks.AccountPickers", "AppBlocks.AntiSpam", "AppBlocks.Attachments", "AppBlocks.Code", "AppBlocks.Documents", "AppBlocks.InteractiveReports", "AppBlocks.ScheduleFormComponent"];

    /// <summary>The bundled assemblies that embed a Schema directory: each installs the definitions it ships.</summary>
    internal static readonly Assembly[] Schemas = Names.Select(Load).Where(assembly => ThemeLibrary.HasEmbeddedDirectory(assembly, "Schema")).ToArray();

    static BundledAppBlocks()
    {
        // Guards against a build that recorded nothing, which would leave every caller checking an empty set.
        if (!Names.Contains("AppBlocks") || !Schemas.Contains(typeof(AppBlocksExtensions).Assembly))
            throw new InvalidOperationException($"The bundled AppBlocks projects recorded at build time ({string.Join(", ", Names)}) do not include AppBlocks and its schema.");
    }

    private static Assembly Load(string name)
    {
        try { return Assembly.Load(name); }
        catch (FileNotFoundException exception)
        {
            throw new InvalidOperationException($"UmbracoAppHost bundles {name}, but the reference site does not reference it.", exception);
        }
    }
}
