using AurorisNet.AppBlocks.Blocks;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Services;
using UmbracoAppHost.Authentication;

namespace UmbracoAppHost.Tests;

/// <summary>
/// A Web Page's Members only setting: a backoffice editor with Update permission passes Public Access on a protected page,
/// but not on one in a members-only branch, while a member in the page's group gets into both.
/// </summary>
[Collection("Umbraco hosts")]
public sealed class MembersOnlyPageTests
{
    [Fact]
    [ResetPublishedContentServices]
    public async Task An_editor_is_kept_out_of_a_members_only_branch_and_a_member_of_its_group_is_not()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var site = await TestSite.StartAsync(new TestSiteOptions { Application = typeof(Program).Assembly }, cancellation);
        using var scope = site.CreateScope();
        var services = scope.ServiceProvider;
        var contents = services.GetRequiredService<IContentService>();
        var types = services.GetRequiredService<IContentTypeService>();
        var home = Publish("Members only site", "appHostWebsite", Constants.System.Root, "members-only-home");
        var staff = Publish("Staff", ApplicationStarter.BlockPageAlias, home.Id, "staff-marker");
        var notes = Publish("Notes", ApplicationStarter.BlockPageAlias, staff.Id, "notes-marker");
        var desk = Publish("Desk", ApplicationStarter.BlockPageAlias, home.Id, "desk-marker");
        var gated = Publish("Member form", ApplicationStarter.BlockPageAlias, home.Id, "private-form-marker",
            (await services.GetRequiredService<ITemplateService>().GetAsync("AppMemberPage"))!.Id);
        var reader = site.CreateMember("staff-reader", "staff-reader@example.invalid", "Staff reader", "Staff");
        // Each entry needs its own rule: a saved rule keeps its key, and a second entry would store it again.
        PublicAccessRule Role() => new() { RuleType = Constants.Conventions.PublicAccess.MemberRoleRuleType, RuleValue = "Staff" };
        var access = services.GetRequiredService<IPublicAccessService>();
        Assert.True(access.Save(new PublicAccessEntry(staff, home, home, [Role()])).Success);
        Assert.True(access.Save(new PublicAccessEntry(desk, home, home, [Role()])).Success);
        await site.WaitForPublishedAsync(notes.Key);
        await site.WaitForPublishedAsync(desk.Key);
        await site.WaitForPublishedAsync(gated.Key);

        using var editor = await site.SignInBackOfficeAsync(site.AdminUserName, site.AdminPassword);
        using var member = await site.SignInMemberAsync(reader);
        using var anonymous = site.CreateClient();
        using var login = await site.GetPageAsync(anonymous, "/member-form/");
        Assert.Equal(System.Net.HttpStatusCode.OK, login.StatusCode);
        Assert.DoesNotContain("private-form-marker", await login.Content.ReadAsStringAsync(cancellation));
        using var denied = await site.GetPageAsync(member, "/member-form/");
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, denied.StatusCode);
        async Task<string> Page(HttpClient client, string path)
            => await (await site.GetPageAsync(client, path)).Content.ReadAsStringAsync(cancellation);

        // Without the setting, the editor's Update permission passes Public Access.
        Assert.Contains("notes-marker", await Page(editor, "/staff/notes/"));
        Assert.Contains("desk-marker", await Page(editor, "/desk/"));

        // With it on the branch, the editor is kept out of the branch, below it included, and nowhere else.
        staff.SetValue(EditorPageAdmission.MembersOnlyProperty, true);
#pragma warning disable CS0618
        Assert.True(contents.Save(staff).Success);
        Assert.True(contents.Publish(staff, ["en"]).Success);
#pragma warning restore CS0618
        await WaitForAsync(async () => !(await Page(editor, "/staff/")).Contains("staff-marker"));
        Assert.DoesNotContain("notes-marker", await Page(editor, "/staff/notes/"));
        Assert.Contains("desk-marker", await Page(editor, "/desk/"));

        // A member of the page's group gets into both.
        Assert.Contains("staff-marker", await Page(member, "/staff/"));
        Assert.Contains("notes-marker", await Page(member, "/staff/notes/"));
        Assert.Contains("desk-marker", await Page(member, "/desk/"));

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

    private static async Task WaitForAsync(Func<Task<bool>> condition)
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            if (await condition()) return;
            await Task.Delay(100);
        }
        Assert.Fail("The published change did not reach the page.");
    }
}
