using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Strings;
using UmbracoAppHost.Testing;

namespace UmbracoAppHost.Pages.Tests;

[Collection("Pages sites")]
public sealed class NativeMemberTests
{
    [Fact]
    public async Task A_native_member_gets_their_own_page_when_revalidating_an_anonymous_response()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var site = await TestSite.StartAsync(new TestSiteOptions
        {
            Application = GetType().Assembly, FirstBootGroup = "Settings",
            WaitForAdministratorRename = false, UseInstallSnapshot = false,
        }, cancellation);
        using var scope = site.CreateScope();
        var services = scope.ServiceProvider;
        Assert.Null(services.GetService<IMemberBackOfficeLink>());
        var templates = services.GetRequiredService<ITemplateService>();
        const string body = """
            @inherits UmbracoViewPage
            @inject UmbracoAppHost.Themes.IPageVisitor Visitor
            @{
                if ((await UmbracoAppHost.Website.AppHostPage.PrepareAsync(Model, Context)).ShouldShortCircuit) { return; }
                var person = await Visitor.GetAsync();
            }
            <p>@(person.IsMember ? person.UserName : "anonymous-visitor")</p>
            <p>@Umbraco.GetDictionaryValueOrDefault("greeting", "no greeting")</p>
            """;
        Assert.True((await templates.CreateAsync("Native member", "NativeMember", body, Constants.Security.SuperUserKey)).Success);
        var template = (await templates.GetAsync("NativeMember"))!;
        var rootType = new ContentType(services.GetRequiredService<IShortStringHelper>(), Constants.System.Root)
        {
            Alias = "nativeMemberPage", Name = "Native member page", AllowedAsRoot = true, AllowedTemplates = [template],
        };
        rootType.SetDefaultTemplate(template);
        Assert.True((await services.GetRequiredService<IContentTypeService>().CreateAsync(rootType, Constants.Security.SuperUserKey)).Success);
        var content = services.GetRequiredService<IContentService>();
        var page = content.Create("Home", Constants.System.Root, rootType.Alias);
        page.TemplateId = template.Id;
#pragma warning disable CS0618
        Assert.True(content.Save(page).Success);
        Assert.True(content.Publish(page, ["*"]).Success);
#pragma warning restore CS0618
        await site.WaitForPublishedAsync(page.Key);

        using var publicClient = site.CreateClient();
        using var initial = await publicClient.GetAsync("/", cancellation);
        Assert.Contains("anonymous-visitor", await initial.Content.ReadAsStringAsync(cancellation));
        Assert.NotNull(initial.Headers.ETag);
        var member = site.CreateMember("native-member", "member@example.test", "Native Member");
        using var signedIn = await site.SignInMemberAsync(member);
        signedIn.DefaultRequestHeaders.IfNoneMatch.Add(initial.Headers.ETag);
        using var personalized = await signedIn.GetAsync("/", cancellation);
        Assert.Equal(HttpStatusCode.OK, personalized.StatusCode);
        Assert.Contains("native-member", await personalized.Content.ReadAsStringAsync(cancellation));
        Assert.True(personalized.Headers.CacheControl?.NoStore);
        Assert.Null(personalized.Headers.ETag);

        // A visitor who holds the page gets a text that was changed outside it.
        await Task.Delay(TimeSpan.FromSeconds(2), cancellation);
        using var current = await publicClient.GetAsync("/", cancellation);
        publicClient.DefaultRequestHeaders.IfNoneMatch.Add(current.Headers.ETag!);
        using (var unchanged = await publicClient.GetAsync("/", cancellation)) Assert.Equal(HttpStatusCode.NotModified, unchanged.StatusCode);
        var language = (await services.GetRequiredService<ILanguageService>().GetAllAsync()).First();
        Assert.True((await services.GetRequiredService<IDictionaryItemService>().CreateAsync(
            new DictionaryItem("greeting") { Translations = [new DictionaryTranslation(language, "changed greeting")] }, Constants.Security.SuperUserKey)).Success);
        using var changed = await publicClient.GetAsync("/", cancellation);
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.Contains("changed greeting", await changed.Content.ReadAsStringAsync(cancellation));
    }
}
