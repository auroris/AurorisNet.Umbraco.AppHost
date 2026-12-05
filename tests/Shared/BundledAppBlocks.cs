using System.Reflection;
using AurorisNet.AppBlocks;
using UmbracoAppHost.Themes;

namespace UmbracoAppHost.Testing;

/// <summary>
/// The AppBlocks projects that src/UmbracoAppHost/UmbracoAppHost.csproj bundles. The build records its BundledProject
/// items in the test assembly (tests/Shared/BundledAppBlocks.targets), so a component added there is covered here.
/// </summary>
internal static class BundledAppBlocks
{
    /// <summary>The assembly name of each bundled project, in the order the project file lists them.</summary>
    internal static readonly string[] Names = typeof(BundledAppBlocks).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .Where(attribute => attribute.Key == "AppBlocksBundledProject").Select(attribute => attribute.Value!).Distinct().ToArray();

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
