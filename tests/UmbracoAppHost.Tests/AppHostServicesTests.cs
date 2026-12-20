using Microsoft.Extensions.DependencyInjection;

namespace UmbracoAppHost.Tests;

/// <summary>
/// The plugins put their own checks around Umbraco's services with <c>AppHostServices.Decorate</c>: the Public Access
/// checker, the user repository, the package manifest readers. A decoration that wrapped another registration, or
/// changed how long the service lives, would leave such a check out without any error.
/// </summary>
public sealed class AppHostServicesTests
{
    [Fact]
    public void A_decoration_wraps_the_last_registration_where_it_stands_and_leaves_the_others()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IName>(new Name("first"));
        services.AddSingleton<IName>(_ => new Name("second"));
        services.AddSingleton<IName, Third>();
        services.AddKeyedSingleton<IName>("other", new Name("keyed"));
        AppHostServices.Decorate<IName>(services, (inner, _) => new Wrapped(inner));
        using var provider = services.BuildServiceProvider();
        Assert.Equal(new[] { "first", "second", "[third]" }, provider.GetServices<IName>().Select(name => name.Value));
        Assert.Equal("[third]", provider.GetRequiredService<IName>().Value);
        Assert.Equal("keyed", provider.GetRequiredKeyedService<IName>("other").Value);

        // A second decoration goes around the first.
        AppHostServices.Decorate<IName>(services, (inner, _) => new Wrapped(inner));
        using var twice = services.BuildServiceProvider();
        Assert.Equal(new[] { "first", "second", "[[third]]" }, twice.GetServices<IName>().Select(name => name.Value));
    }

    [Theory]
    [InlineData(ServiceLifetime.Singleton)]
    [InlineData(ServiceLifetime.Scoped)]
    [InlineData(ServiceLifetime.Transient)]
    public void A_decorated_service_lives_as_long_as_it_did_and_the_container_still_disposes_the_one_inside(ServiceLifetime lifetime)
    {
        var created = new List<Name>();
        IServiceCollection services = new ServiceCollection();
        services.Add(ServiceDescriptor.Describe(typeof(IName), _ =>
        {
            created.Add(new Name("inner"));
            return created[^1];
        }, lifetime));
        AppHostServices.Decorate<IName>(services, (inner, _) => new Wrapped(inner));
        var provider = services.BuildServiceProvider();
        IName first, again, elsewhere;
        using (var scope = provider.CreateScope())
        {
            first = scope.ServiceProvider.GetRequiredService<IName>();
            again = scope.ServiceProvider.GetRequiredService<IName>();
            Assert.Equal("[inner]", first.Value);
            using var other = provider.CreateScope();
            elsewhere = other.ServiceProvider.GetRequiredService<IName>();
        }
        Assert.Equal(lifetime != ServiceLifetime.Transient, ReferenceEquals(first, again));
        Assert.Equal(lifetime == ServiceLifetime.Singleton, ReferenceEquals(first, elsewhere));
        Assert.Equal(lifetime switch { ServiceLifetime.Singleton => 1, ServiceLifetime.Scoped => 2, _ => 3 }, created.Count);
        // The scopes are gone: what they created is disposed, and a singleton waits for the container.
        Assert.All(created, name => Assert.Equal(lifetime != ServiceLifetime.Singleton, name.Disposed));
        provider.Dispose();
        Assert.All(created, name => Assert.True(name.Disposed));
    }

    private interface IName
    {
        string Value { get; }
    }

    private sealed class Name(string value) : IName, IDisposable
    {
        public string Value => value;
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    private sealed class Third : IName
    {
        public string Value => "third";
    }

    private sealed class Wrapped(IName inner) : IName
    {
        public string Value => $"[{inner.Value}]";
    }
}
