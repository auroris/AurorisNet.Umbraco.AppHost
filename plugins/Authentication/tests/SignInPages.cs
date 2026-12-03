using AurorisNet.AppBlocks.Blocks;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Serialization;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Strings;
using UmbracoAppHost.Authentication;

namespace UmbracoAppHost.Tests;

internal static class SignInPages
{
    public static async Task<IContent> InstallAsync(TestSite site, bool automaticSignIn = false)
    {
        using var scope = site.CreateScope();
        var services = scope.ServiceProvider;
        var templates = services.GetRequiredService<ITemplateService>();
        const string view = """
            @inherits UmbracoViewPage
            @inject UmbracoAppHost.Authentication.SiteVisitor Visitor
            @await Component.InvokeAsync("WebsiteBlocks", new { page = Model })
            @{ await Visitor.ResolveAsync(); }
            @if (Visitor.IsMember) {
                <p>member-page-marker</p>
                <form method="post" action="@Url.Content("~/application/account/logout")">
                    @Html.AntiForgeryToken()
                    <input type="hidden" name="returnUrl" value="@Url.Content("~/sign-in/")" />
                    <button>Sign out</button>
                </form>
            }
            """;
        Assert.True((await templates.CreateAsync("Sign-in test", "SignInTest", view, Constants.Security.SuperUserKey)).Success);
        var template = (await templates.GetAsync("SignInTest"))!;
        var types = services.GetRequiredService<IContentTypeService>();
        var grid = new DataType(services.GetRequiredService<DataEditorCollection>().Single(e => e.Alias == "Umbraco.BlockGrid"),
            services.GetRequiredService<IConfigurationEditorJsonSerializer>())
        {
            Name = "Sign-in test grid", EditorUiAlias = "Umb.PropertyEditorUi.BlockGrid",
            ConfigurationData = new Dictionary<string, object> { ["blocks"] = new[] { MemberSignInBlock.BlockAlias, BlockDefinitionKeys.HtmlAlias }
                .Select(alias => new { contentElementTypeKey = types.Get(alias)!.Key, allowAtRoot = true }).ToArray() },
        };
        Assert.True((await services.GetRequiredService<IDataTypeService>().CreateAsync(grid, Constants.Security.SuperUserKey)).Success);
        var strings = services.GetRequiredService<IShortStringHelper>();
        var type = new ContentType(strings, Constants.System.Root) {
            Alias = "signInTestPage", Name = "Sign-in page", AllowedAsRoot = true, Variations = ContentVariation.Culture, AllowedTemplates = [template],
        };
        type.SetDefaultTemplate(template);
        type.AddPropertyType(new PropertyType(strings, grid) { Alias = "applicationBlocks", Name = "Blocks", Variations = ContentVariation.Culture });
        Assert.True((await types.CreateAsync(type, Constants.Security.SuperUserKey)).Success);
        var contents = services.GetRequiredService<IContentService>();
#pragma warning disable CS0618
        IContent Publish(string name, int parent, bool automatic)
        {
            var page = contents.Create(name, parent, type.Alias);
            page.SetCultureName(name, "en");
            page.TemplateId = template.Id;
            var blocks = new AppBlockValues();
            blocks.Place(blocks.Add(types.Get(MemberSignInBlock.BlockAlias)!.Key, new { automaticSignIn = automatic ? "1" : "0" }));
            page.SetValue("applicationBlocks", blocks.ToJson(), "en");
            Assert.True(contents.Save(page).Success);
            Assert.True(contents.Publish(page, ["en"]).Success);
            return page;
        }
#pragma warning restore CS0618
        var home = Publish("Home", Constants.System.Root, false);
        Publish("Sign in", home.Id, automaticSignIn);
        var destination = Publish("Orders form", home.Id, true);
        await site.WaitForPublishedAsync(destination.Key);
        return destination;
    }
}
