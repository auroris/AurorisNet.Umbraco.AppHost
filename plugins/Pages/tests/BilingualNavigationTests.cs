using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Models.ContentEditing;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Serialization;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Strings;
using Umbraco.Community.UmbNav.Core.Converters;
using UmbracoAppHost.Testing;
using UmbracoAppHost.Website;

namespace UmbracoAppHost.Pages.Tests;

[Collection("Pages sites")]
public sealed class BilingualNavigationTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData("  ", false)]
    [InlineData("null", false)]
    [InlineData("[]", false)]
    [InlineData(" [ \r\n ] ", false)]
    [InlineData("[{}]", true)]
    [InlineData("{\"legacy\":true}", true)]
    [InlineData("[broken", true)]
    public void Only_empty_menu_values_skip_conversion(string? source, bool authored)
        => Assert.Equal(authored, PageNavigation.HasAuthoredMenu(source));

    [Fact]
    public async Task Menus_fall_back_on_the_nearest_page_and_redirects_preserve_the_requested_site_and_culture()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var menuLog = new MenuLog();
        await using var site = await TestSite.StartAsync(new TestSiteOptions
        {
            Application = GetType().Assembly,
            ConfigureBuilder = builder => builder.Services.AddSingleton<ILogger<UmbNavValueConverter>>(menuLog),
            FirstBootGroup = "Settings",
            UseInstallSnapshot = false,
            WaitForAdministratorRename = false,
            TestLoginRoute = false,
        }, cancellation);
        using var scope = site.CreateScope();
        var services = scope.ServiceProvider;
        var templates = services.GetRequiredService<ITemplateService>();
        const string menuView = """
            @inherits UmbracoViewPage
            @using UmbracoAppHost.Website
            @inject Umbraco.Cms.Core.Services.Navigation.IDocumentNavigationQueryService Navigation
            @inject Umbraco.Cms.Core.Services.Navigation.IPublishedContentStatusFilteringService Published
            @{
                if ((await AppHostPage.PrepareAsync(Model, Context)).ShouldShortCircuit) { return; }
            }
            @foreach (var entry in Model.NavigationMenu(Navigation, Published) ?? []) { <p>@entry.Name</p> }
            """;
        Assert.True((await templates.CreateAsync("Navigation test", "NavigationTest", menuView, Constants.Security.SuperUserKey)).Success);
        var template = (await templates.GetAsync("NavigationTest"))!;
        var strings = services.GetRequiredService<IShortStringHelper>();
        var types = services.GetRequiredService<IContentTypeService>();
        var pageType = new ContentType(strings, Constants.System.Root)
        {
            Alias = "navigationTestPage", Name = "Navigation test page", AllowedAsRoot = true,
            Variations = ContentVariation.Culture, AllowedTemplates = [template],
        };
        pageType.SetDefaultTemplate(template);
        Assert.True(pageType.AddContentType(types.Get("navigationMenu")!));
        var linkPicker = new DataType(
            services.GetRequiredService<DataEditorCollection>().Single(editor => editor.Alias == Constants.PropertyEditors.Aliases.MultiUrlPicker),
            services.GetRequiredService<IConfigurationEditorJsonSerializer>())
        {
            Name = "Test single link", EditorUiAlias = "Umb.PropertyEditorUi.MultiUrlPicker",
            ConfigurationData = new Dictionary<string, object> { ["maxNumber"] = 1 },
        };
        Assert.True((await services.GetRequiredService<IDataTypeService>().CreateAsync(linkPicker, Constants.Security.SuperUserKey)).Success);
        pageType.AddPropertyType(new PropertyType(strings, linkPicker) { Alias = "destination", Name = "Destination", Variations = ContentVariation.Culture });
        Assert.True((await types.CreateAsync(pageType, Constants.Security.SuperUserKey)).Success);

        var contents = services.GetRequiredService<IContentService>();
#pragma warning disable CS0618
        IContent Publish(string english, string french, int parent, Action<IContent>? edit = null)
        {
            var page = contents.Create(english, parent, pageType.Alias);
            page.TemplateId = template.Id;
            page.SetCultureName(english, "en");
            page.SetCultureName(french, "fr");
            edit?.Invoke(page);
            Assert.True(contents.Save(page).Success);
            Assert.True(contents.Publish(page, ["*"]).Success);
            return page;
        }
#pragma warning restore CS0618
        static string Menu(string name) => JsonSerializer.Serialize(new[] { new { key = Guid.NewGuid(), name, itemType = "Title", children = Array.Empty<object>() } });
        static string LinkTo(IContent target) => JsonSerializer.Serialize(new[] { new { name = target.Name, udi = $"umb://document/{target.Key:N}", queryString = "?p=1#part" } });

        var home = Publish("Home", "Accueil", Constants.System.Root, page =>
        {
            page.SetValue("topNavigationMenu", Menu("Ancestor English"), "en");
            page.SetValue("topNavigationMenu", Menu("Ancestor French"), "fr");
        });
        var other = Publish("Other", "Autre", Constants.System.Root);
        var domains = services.GetRequiredService<IDomainService>();
        foreach (var (root, host) in new[] { (home, "one"), (other, "two") })
        {
            Assert.True((await domains.UpdateDomainsAsync(root.Key, new DomainsUpdateModel
            {
                DefaultIsoCode = "en",
                Domains = [
                    new DomainModel { DomainName = $"{host}-en.pages.test", IsoCode = "en" },
                    new DomainModel { DomainName = $"{host}-fr.pages.test", IsoCode = "fr" },
                ],
            })).Success);
        }
        var menu = Publish("Menu", "Menu", home.Id, page => page.SetValue("topNavigationMenu", Menu("Local English"), "en"));
        Publish("Unset", "Unset", home.Id);
        Publish("Empty", "Empty", home.Id, page => page.SetValue("topNavigationMenu", "[]", "en"));
        Publish("Cleared", "Cleared", home.Id, page =>
        {
            page.SetValue("topNavigationMenu", Menu("Local English"), "en");
            page.SetValue("topNavigationMenu", "[]", "fr");
        });
        var contact = Publish("Contact", "Ecrire", other.Id);
        Publish("Across", "Across", home.Id, page => page.SetValue("destination", LinkTo(contact), "en"));
        var sameSite = Publish("Within", "Within", home.Id, page => page.SetValue("destination", LinkTo(menu), "en"));
        await site.WaitForPublishedAsync(sameSite.Key);

        using var client = site.CreateClient();
        foreach (var (culture, slug) in new[] { ("en", "contact"), ("fr", "ecrire") })
        {
            client.DefaultRequestHeaders.Host = $"one-{culture}.pages.test";
            var html = await client.GetStringAsync("/menu/", cancellation);
            Assert.Contains("Local English", html);
            Assert.DoesNotContain("Ancestor French", html);

            var ancestor = culture == "fr" ? "Ancestor French" : "Ancestor English";
            Assert.Contains(ancestor, await client.GetStringAsync("/unset/", cancellation));
            Assert.Contains(ancestor, await client.GetStringAsync("/empty/", cancellation));
            Assert.Contains(culture == "fr" ? ancestor : "Local English", await client.GetStringAsync("/cleared/", cancellation));

            using var across = await client.GetAsync("/across/", cancellation);
            Assert.Equal(HttpStatusCode.Found, across.StatusCode);
            Assert.Equal($"http://two-{culture}.pages.test/{slug}/?p=1#part", across.Headers.Location?.OriginalString);
            using var within = await client.GetAsync("/within/", cancellation);
            Assert.Equal(HttpStatusCode.Found, within.StatusCode);
            Assert.Equal("/menu/?p=1#part", within.Headers.Location?.OriginalString);
        }
        Assert.Empty(menuLog.Warnings);
    }

    private sealed class MenuLog : ILogger<UmbNavValueConverter>
    {
        public ConcurrentQueue<string> Warnings { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) Warnings.Enqueue(formatter(state, exception));
        }
    }
}
