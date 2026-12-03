using AurorisNet.AppBlocks;
using AurorisNet.AppBlocks.Connections;

namespace UmbracoAppHost;

public static class AppHostServices
{
    public static string? SingleApplicationDatabase(AppBlocksBuilder appBlocks, ConnectionCatalog catalog)
    {
        var databases = appBlocks.ConnectionNames.Where(catalog.IsApplicationDatabase).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return databases.Length == 1 ? databases[0] : null;
    }

    /// <summary>Wraps the last registration of <typeparamref name="T"/>, keeping its lifetime.</summary>
    public static void Decorate<T>(IServiceCollection services, Func<T, IServiceProvider, T> decorate) where T : class
    {
        var registration = services.Last(service => service.ServiceType == typeof(T) && !service.IsKeyedService);
        Decorate(services, registration, decorate);
    }

    internal static void Decorate<T>(IServiceCollection services, ServiceDescriptor registration, Func<T, IServiceProvider, T> decorate) where T : class
    {
        // Let DI create and dispose both services, preserving their lifetime and their position in collections.
        var native = registration.ImplementationInstance is { } instance
            ? ServiceDescriptor.KeyedSingleton(typeof(T), registration, instance)
            : registration.ImplementationFactory is { } factory
                ? ServiceDescriptor.DescribeKeyed(typeof(T), registration, (provider, _) => factory(provider), registration.Lifetime)
                : ServiceDescriptor.DescribeKeyed(typeof(T), registration, registration.ImplementationType!, registration.Lifetime);
        var index = services.IndexOf(registration);
        services[index] = ServiceDescriptor.Describe(typeof(T), provider =>
            decorate(provider.GetRequiredKeyedService<T>(registration), provider), registration.Lifetime);
        services.Add(native);
    }
}
