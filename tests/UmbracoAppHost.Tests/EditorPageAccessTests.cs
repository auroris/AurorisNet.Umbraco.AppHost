using AurorisNet.AppBlocks.Blocks;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Services;

namespace UmbracoAppHost.Tests;

[Collection("Umbraco hosts")]
public sealed class EditorPageAccessTests
{
    [Fact]
    [ResetPublishedContentServices]
    public async Task Editors_can_view_a_protected_branch_while_visitors_still_need_the_member_group()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var site = await TestSite.StartAsync(new TestSiteOptions { Application = typeof(Program).Assembly }, cancellation);
        using var scope = site.CreateScope();
        var services = scope.ServiceProvider;
        var contents = services.GetRequiredService<IContentService>();
        var types = services.GetRequiredService<IContentTypeService>();
        var home = Publish("Test site", "appHostWebsite", Constants.System.Root, "home-marker");
        var staff = Publish("Staff", ApplicationStarter.BlockPageAlias, home.Id, "staff-marker");
        var notes = Publish("Notes", ApplicationStarter.BlockPageAlias, staff.Id, "notes-marker");
        var gated = Publish("Member form", ApplicationStarter.BlockPageAlias, home.Id, "private-form-marker",
            (await services.GetRequiredService<ITemplateService>().GetAsync("AppMemberPage"))!.Id);
        var reader = site.CreateMember("staff-reader", "staff-reader@example.invalid", "Staff reader", "Staff");
        var visitor = site.CreateMember("visitor", "visitor@example.invalid", "Visitor");
        var role = new PublicAccessRule { RuleType = Constants.Conventions.PublicAccess.MemberRoleRuleType, RuleValue = "Staff" };
        var access = services.GetRequiredService<IPublicAccessService>();
        Assert.True(access.Save(new PublicAccessEntry(staff, home, home, [role])).Success);
        await site.WaitForPublishedAsync(notes.Key);
        await site.WaitForPublishedAsync(gated.Key);

        using var editor = await site.SignInBackOfficeAsync(site.AdminUserName, site.AdminPassword);
        using var member = await site.SignInMemberAsync(reader);
        using var otherMember = await site.SignInMemberAsync(visitor);
        using var anonymous = site.CreateClient();
        using var login = await site.GetPageAsync(anonymous, "/member-form/");
        Assert.Equal(System.Net.HttpStatusCode.OK, login.StatusCode);
        Assert.DoesNotContain("private-form-marker", await login.Content.ReadAsStringAsync(cancellation));
        using var denied = await site.GetPageAsync(member, "/member-form/");
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, denied.StatusCode);

        foreach (var (path, marker) in new[] { ("/staff/", "staff-marker"), ("/staff/notes/", "notes-marker") })
        {
            Assert.Contains(marker, await Page(editor, path));
            Assert.Contains(marker, await Page(member, path));
            Assert.DoesNotContain(marker, await Page(otherMember, path));
            Assert.DoesNotContain(marker, await Page(anonymous, path));
        }

        async Task<string> Page(HttpClient client, string path)
        {
            using var response = await site.GetPageAsync(client, path);
            return await response.Content.ReadAsStringAsync(cancellation);
        }

        IContent Publish(string name, string alias, int parent, string marker, int? template = null)
        {
            var page = contents.Create(name, parent, alias);
            page.TemplateId = template ?? types.Get(alias)!.DefaultTemplate!.Id;
            page.SetCultureName(name, "en");
            var blocks = new AppBlockValues();
            blocks.Place(blocks.Add(BlockDefinitionKeys.HtmlAlias, new { html = $"<p>{marker}</p>" }));
            page.SetValue(ApplicationStarter.BlockPropertyAlias, blocks.ToJson(), "en");
#pragma warning disable CS0618
            Assert.True(contents.Save(page).Success);
            Assert.True(contents.Publish(page, ["en"]).Success);
#pragma warning restore CS0618
            return page;
        }
    }
}
