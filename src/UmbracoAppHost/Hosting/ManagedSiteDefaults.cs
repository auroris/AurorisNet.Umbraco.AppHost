using System.Reflection;

namespace UmbracoAppHost.Hosting;

/// <summary>The lowest configuration layer of a managed site, populated during plugin composition.</summary>
internal sealed class ManagedSiteDefaults : ConfigurationProvider, IConfigurationSource
{
    public IConfigurationProvider Build(IConfigurationBuilder builder) => this;

    public void Add(Assembly assembly, string resourceName, bool required = false)
    {
        using var stream = assembly.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            if (required) throw new InvalidOperationException($"Missing embedded configuration resource '{resourceName}' in {assembly.GetName().Name}.");
            return;
        }
        using var json = (ConfigurationRoot)new ConfigurationBuilder().AddJsonStream(stream).Build();
        foreach (var setting in json.AsEnumerable())
            if (setting.Value is not null) Set(setting.Key, setting.Value);
    }
}
