using System.Net;
using System.Text.Json;
using AurorisNet.AppBlocks.Blocks;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Services;
using UmbracoAppHost.Application;
using UmbracoAppHost.Authentication;

namespace UmbracoAppHost.Tests;

/// <summary>
/// One reference site for the page access tests. Each test publishes a site root of its own, so the tests share the
/// start and nothing else.
/// </summary>
public sealed class EditorPageAccessSite : IAsyncLifetime
{
    /// <summary>A Public Access rule type the host registers beside the built-in one.</summary>
    public const string RegisteredRuleType = "TestStaffPortal";

    public static readonly Guid StaffDeskKey = ApplicationPages.Key("page-access-tests", "Staff desk");
    public static readonly Guid MemberDeskKey = ApplicationPages.Key("page-access-tests", "Member desk");

    public TestSite Site { get; private set; } = null!;

    public async ValueTask InitializeAsync() => Site = await TestSite.StartAsync(new TestSiteOptions
    {
        Application = typeof(Program).Assembly,
        ConfigureBuilder = builder =>
        {
            builder.Services.AddSignedInMemberRuleType(RegisteredRuleType);
            builder.Services.AddSingleton(new ApplicationPageRole(StaffDeskKey, "Staff"));
            builder.Services.AddSingleton(new ApplicationPageRole(MemberDeskKey, ""));
        },
    }, TestContext.Current.CancellationToken);

    public ValueTask DisposeAsync() => Site is null ? ValueTask.CompletedTask : Site.DisposeAsync();
}

[Collection("Umbraco hosts")]
public sealed class EditorPageAccessTests(EditorPageAccessSite fixture) : IClassFixture<EditorPageAccessSite>
{
    [Fact]
    public async Task Editors_can_view_a_protected_branch_while_visitors_still_need_the_member_group()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var site = fixture.Site;
        using var scope = site.CreateScope();
        var services = scope.ServiceProvider;
        var home = Publish(services, "Test site", "appHostWebsite", Constants.System.Root, "home-marker");
        var staff = Publish(services, "Staff", ApplicationStarter.BlockPageAlias, home.Id, "staff-marker");
        var notes = Publish(services, "Notes", ApplicationStarter.BlockPageAlias, staff.Id, "notes-marker");
        var gated = Publish(services, "Member form", ApplicationStarter.BlockPageAlias, home.Id, "private-form-marker",
            (await services.GetRequiredService<ITemplateService>().GetAsync("AppMemberPage"))!.Id);
        var reader = site.CreateMember("staff-reader", "staff-reader@example.invalid", "Staff reader", "Staff");
        var visitor = site.CreateMember("visitor", "visitor@example.invalid", "Visitor");
        Protect(services, staff, home, Constants.Conventions.PublicAccess.MemberRoleRuleType, "Staff");
        await site.WaitForPublishedAsync(notes.Key);
        await site.WaitForPublishedAsync(gated.Key);

        using var editor = await site.SignInBackOfficeAsync(site.AdminUserName, site.AdminPassword);
        using var member = await site.SignInMemberAsync(reader);
        using var otherMember = await site.SignInMemberAsync(visitor);
        using var anonymous = site.CreateClient();
        using var login = await site.GetPageAsync(anonymous, "/member-form/");
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.DoesNotContain("private-form-marker", await login.Content.ReadAsStringAsync(cancellation));
        // A member page nobody registered a role for is closed to every member, and says so.
        using var denied = await site.GetPageAsync(member, "/member-form/");
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        var refusal = await denied.Content.ReadAsStringAsync(cancellation);
        Assert.DoesNotContain("private-form-marker", refusal);
        Assert.Contains("No member group can open this page yet.", refusal);

        foreach (var (path, marker) in new[] { ("/staff/", "staff-marker"), ("/staff/notes/", "notes-marker") })
        {
            Assert.Contains(marker, await Page(editor, path));
            Assert.Contains(marker, await Page(member, path));
            Assert.DoesNotContain(marker, await Page(otherMember, path));
            Assert.DoesNotContain(marker, await Page(anonymous, path));
        }
    }

    [Fact]
    public async Task A_signed_in_member_rule_admits_every_member_in_good_standing_and_nobody_else()
    {
        var site = fixture.Site;
        using var scope = site.CreateScope();
        var services = scope.ServiceProvider;
        var home = Publish(services, "Rule site", "appHostWebsite", Constants.System.Root, "rule-home-marker");
        var anyMember = Publish(services, "Any member", ApplicationStarter.BlockPageAlias, home.Id, "any-member-marker");
        var below = Publish(services, "Below", ApplicationStarter.BlockPageAlias, anyMember.Id, "below-any-member-marker");
        var registered = Publish(services, "Registered rule", ApplicationStarter.BlockPageAlias, home.Id, "registered-rule-marker");
        var otherCasing = Publish(services, "Other casing", ApplicationStarter.BlockPageAlias, home.Id, "other-casing-marker");
        Protect(services, anyMember, home, SignedInMemberAccess.RuleType, "members");
        Protect(services, registered, home, EditorPageAccessSite.RegisteredRuleType, "members");
        // Rule types are compared exactly, so this one is a rule no member can meet.
        Protect(services, otherCasing, home, SignedInMemberAccess.RuleType.ToLowerInvariant(), "members");
        await site.WaitForPublishedAsync(below.Key);
        await site.WaitForPublishedAsync(otherCasing.Key);
        (string Path, string Marker)[] memberPages =
        [
            ("/any-member/", "any-member-marker"), ("/any-member/below/", "below-any-member-marker"), ("/registered-rule/", "registered-rule-marker"),
        ];

        // The member belongs to no group at all.
        var plain = site.CreateMember("rule-plain", "rule-plain@example.invalid", "Rule plain");
        using var member = await site.SignInMemberAsync(plain);
        using var anonymous = site.CreateClient();
        using var editor = await site.SignInBackOfficeAsync(site.AdminUserName, site.AdminPassword);
        foreach (var (path, marker) in memberPages)
        {
            Assert.Contains(marker, await Page(member, path));
            Assert.DoesNotContain(marker, await Page(anonymous, path));
            // An editor is no member: the rule asks for a member session, whatever the editor may update.
            Assert.DoesNotContain(marker, await Page(editor, path));
        }
        Assert.DoesNotContain("other-casing-marker", await Page(member, "/other-casing/"));
        Assert.DoesNotContain("other-casing-marker", await Page(anonymous, "/other-casing/"));
        // To the editor that page is an ordinary protected page, which the Update permission opens.
        Assert.Contains("other-casing-marker", await Page(editor, "/other-casing/"));

        // The same editor with a member session beside the backoffice one is a member.
        using (var signedIn = await site.GetPageAsync(editor, $"/__tests/login/{plain.Id}?scheme=member&name=Rule%20plain"))
            Assert.Equal(HttpStatusCode.OK, signedIn.StatusCode);
        Assert.Contains("any-member-marker", await Page(editor, "/any-member/"));

        // A session that outlives the account's good standing opens nothing.
        var members = services.GetRequiredService<IMemberService>();
        foreach (var (username, close) in new (string, Action<IMember>)[]
                 {
                     ("rule-disabled", closed => closed.IsApproved = false), ("rule-locked", closed => closed.IsLockedOut = true),
                 })
        {
            var account = site.CreateMember(username, username + "@example.invalid", username);
            using var session = await site.SignInMemberAsync(account);
            Assert.Contains("any-member-marker", await Page(session, "/any-member/"));
            var stored = members.GetById(account.Key)!;
            close(stored);
            Assert.True(members.Save(stored, Constants.Security.SuperUserId).Success);
            foreach (var (path, marker) in memberPages) Assert.DoesNotContain(marker, await Page(session, path));
        }
    }

    [Fact]
    public async Task An_editor_needs_the_Update_permission_and_an_active_account_to_view_a_protected_page()
    {
        var site = fixture.Site;
        using var scope = site.CreateScope();
        var services = scope.ServiceProvider;
        var home = Publish(services, "Editor site", "appHostWebsite", Constants.System.Root, "editor-home-marker");
        var desk = Publish(services, "Editor desk", ApplicationStarter.BlockPageAlias, home.Id, "editor-desk-marker");
        Protect(services, desk, home, Constants.Conventions.PublicAccess.MemberRoleRuleType, "Editor desk readers");
        await site.WaitForPublishedAsync(desk.Key);

        var permitted = await site.CreateUserAsync("page-editor", "page-editor@example.invalid", "Page editor");
        // The sensitive data group grants no permission on any page.
        var onlooker = await site.CreateUserAsync("page-onlooker", "page-onlooker@example.invalid", "Page onlooker", "sensitiveData");
        using var permittedSession = await BackOfficeSession(permitted);
        using var onlookerSession = await BackOfficeSession(onlooker);
        Assert.Contains("editor-desk-marker", await Page(permittedSession, "/editor-desk/"));
        Assert.DoesNotContain("editor-desk-marker", await Page(onlookerSession, "/editor-desk/"));

        var users = services.GetRequiredService<IUserService>();
        var disabled = (await users.GetAsync(permitted.Key))!;
        disabled.IsApproved = false;
        users.Save(disabled);
        Assert.DoesNotContain("editor-desk-marker", await Page(permittedSession, "/editor-desk/"));

        async Task<HttpClient> BackOfficeSession(IUser user)
        {
            var client = site.CreateClient();
            using var signedIn = await site.GetPageAsync(client, $"/__tests/login/{user.Key}?scheme=backoffice&name={Uri.EscapeDataString(user.Name!)}");
            Assert.Equal(HttpStatusCode.OK, signedIn.StatusCode);
            return client;
        }
    }

    [Fact]
    public async Task A_member_page_admits_the_roles_registered_for_it_and_tells_other_members_what_it_needs()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var site = fixture.Site;
        using var scope = site.CreateScope();
        var services = scope.ServiceProvider;
        var pages = services.GetRequiredService<ApplicationPages>();
        var home = Publish(services, "Role site", "appHostWebsite", Constants.System.Root, "role-home-marker");
        var staffDesk = await MemberPage(EditorPageAccessSite.StaffDeskKey, "Staff desk", "staff-desk-marker");
        var memberDesk = await MemberPage(EditorPageAccessSite.MemberDeskKey, "Member desk", "member-desk-marker");
        await site.WaitForPublishedAsync(memberDesk.Key);

        // Asking again for a page that exists returns that page rather than a second one.
        var again = pages.GetOrCreate(EditorPageAccessSite.StaffDeskKey, "Another name", home.Id, ApplicationStarter.BlockPageAlias);
        Assert.Equal(staffDesk.Id, again.Id);
        Assert.Equal("Staff desk", again.GetCultureName("en"));
        Assert.Contains("'noSuchType'", Assert.Throws<InvalidOperationException>(() =>
            pages.GetOrCreate(Guid.NewGuid(), "Nothing", home.Id, "noSuchType")).Message);
        Assert.Contains("'NoSuchTemplate'", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            pages.SetMemberTemplateAsync(again, "NoSuchTemplate"))).Message);

        using var staff = await site.SignInMemberAsync(site.CreateMember("role-staff", "role-staff@example.invalid", "Role staff", "Staff"));
        using var other = await site.SignInMemberAsync(site.CreateMember("role-other", "role-other@example.invalid", "Role other", "Readers"));
        using var anonymous = site.CreateClient();

        using (var admitted = await site.GetPageAsync(staff, "/staff-desk/"))
        {
            Assert.Equal(HttpStatusCode.OK, admitted.StatusCode);
            Assert.Contains("staff-desk-marker", await admitted.Content.ReadAsStringAsync(cancellation));
        }
        using (var refused = await site.GetPageAsync(other, "/staff-desk/"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            var html = await refused.Content.ReadAsStringAsync(cancellation);
            Assert.DoesNotContain("staff-desk-marker", html);
            Assert.Contains("This page is for members of Staff.", html);
        }
        // A role registered as empty admits any member.
        foreach (var member in new[] { staff, other })
        {
            using var admitted = await site.GetPageAsync(member, "/member-desk/");
            Assert.Equal(HttpStatusCode.OK, admitted.StatusCode);
            Assert.Contains("member-desk-marker", await admitted.Content.ReadAsStringAsync(cancellation));
        }
        foreach (var (path, marker) in new[] { ("/staff-desk/", "staff-desk-marker"), ("/member-desk/", "member-desk-marker") })
        {
            using var signIn = await site.GetPageAsync(anonymous, path);
            Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
            Assert.DoesNotContain(marker, await signIn.Content.ReadAsStringAsync(cancellation));
        }

        async Task<IContent> MemberPage(Guid key, string name, string marker)
        {
            var page = pages.GetOrCreate(key, name, home.Id, ApplicationStarter.BlockPageAlias);
            Assert.Equal(key, page.Key);
            page.SetCultureName(name, "en");
            page.SetValue(ApplicationStarter.BlockPropertyAlias, Blocks(marker), "en");
            await pages.SetMemberTemplateAsync(page);
            pages.Publish(page);
            return page;
        }
    }

    [Fact]
    public async Task An_authored_menu_shows_each_visitor_the_entries_that_have_something_for_them()
    {
        var site = fixture.Site;
        using var scope = site.CreateScope();
        var services = scope.ServiceProvider;
        var contents = services.GetRequiredService<IContentService>();
        var home = Publish(services, "Menu site", "appHostWebsite", Constants.System.Root, "menu-home-marker");
        var open = Publish(services, "Menu open", ApplicationStarter.BlockPageAlias, home.Id, "menu-open-marker");
        var staff = Publish(services, "Menu staff", ApplicationStarter.BlockPageAlias, home.Id, "menu-staff-marker");
        Protect(services, staff, home, Constants.Conventions.PublicAccess.MemberRoleRuleType, "Staff");
        static object Link(string name, string url) => new { key = Guid.NewGuid(), name, itemType = "Link", url, children = Array.Empty<object>() };
        home.SetValue("topNavigationMenu", JsonSerializer.Serialize(new[]
        {
            new { key = Guid.NewGuid(), name = "Greeting for {{ USER.Name }}", itemType = "Title", children = Array.Empty<object>() },
            Link("Backoffice entry", "{{user.backoffice}}"),
            Link("Sign out entry", "{{user.signout}}"),
            Link("Mailbox of {{user.email}}", "/menu-open/"),
            Link("Mistyped {{user.nmae}}", "/menu-open/"),
            new
            {
                key = Guid.NewGuid(), name = "Staff entry", itemType = "Document", contentKey = staff.Key, udi = $"umb://document/{staff.Key:N}", published = true,
                children = new[] { Link("Below staff entry", "/menu-open/") },
            },
            Link("Open entry", "/menu-open/"),
        }), "en");
#pragma warning disable CS0618
        Assert.True(contents.Save(home).Success);
        Assert.True(contents.Publish(home, ["en"]).Success);
#pragma warning restore CS0618
        await site.WaitForPublishedAsync(open.Key);
        await site.WaitForPublishedAsync(staff.Key);

        using var anonymous = site.CreateClient();
        using var reader = await site.SignInMemberAsync(site.CreateMember("menu-reader", "menu-reader@example.invalid", "Menu reader", "Staff"));
        using var outsider = await site.SignInMemberAsync(site.CreateMember("menu-outsider", "menu-outsider@example.invalid", "Menu outsider"));
        using var editor = await site.SignInBackOfficeAsync(site.AdminUserName, site.AdminPassword);

        var visitor = await Page(anonymous, "/menu-open/");
        Assert.Contains("menu-open-marker", visitor);
        Assert.Contains("Open entry", visitor);
        // A token nobody knows stays as typed, so the typing mistake shows.
        Assert.Contains("Mistyped {{user.nmae}}", visitor);
        foreach (var hidden in new[] { "Greeting for", "Backoffice entry", "Sign out entry", "Mailbox of", "Staff entry", "Below staff entry", "/application/account/logout" })
            Assert.DoesNotContain(hidden, visitor);

        var member = await Page(reader, "/menu-open/");
        Assert.Contains("Greeting for Menu reader", member);
        Assert.Contains("Mailbox of menu-reader@example.invalid", member);
        // Signing out is a form, because it is a POST.
        Assert.Contains("action=\"/application/account/logout\"", member);
        Assert.Contains("Sign out entry", member);
        Assert.Contains("Staff entry", member);
        Assert.Contains("Below staff entry", member);
        Assert.DoesNotContain("Backoffice entry", member);

        // An entry for a page this member may not open goes with everything beneath it.
        var other = await Page(outsider, "/menu-open/");
        Assert.Contains("Greeting for Menu outsider", other);
        Assert.DoesNotContain("Staff entry", other);
        Assert.DoesNotContain("Below staff entry", other);

        // A backoffice session is no member: it brings the backoffice link and the pages its editor may open, and nothing of a member's.
        var backOffice = await Page(editor, "/menu-open/");
        Assert.Contains("Backoffice entry", backOffice);
        Assert.Contains("href=\"/umbraco\"", backOffice);
        Assert.Contains("Staff entry", backOffice);
        foreach (var hidden in new[] { "Greeting for", "Sign out entry", "Mailbox of", "/application/account/logout" })
            Assert.DoesNotContain(hidden, backOffice);
    }

    private async Task<string> Page(HttpClient client, string path)
    {
        using var response = await fixture.Site.GetPageAsync(client, path);
        return await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
    }

    private static void Protect(IServiceProvider services, IContent page, IContent refusal, string ruleType, string ruleValue)
        => Assert.True(services.GetRequiredService<IPublicAccessService>().Save(
            new PublicAccessEntry(page, refusal, refusal, [new PublicAccessRule { RuleType = ruleType, RuleValue = ruleValue }])).Success);

    private static string Blocks(string marker)
    {
        var blocks = new AppBlockValues();
        blocks.Place(blocks.Add(BlockDefinitionKeys.HtmlAlias, new { html = $"<p>{marker}</p>" }));
        return blocks.ToJson();
    }

    private static IContent Publish(IServiceProvider services, string name, string alias, int parent, string marker, int? template = null)
    {
        var contents = services.GetRequiredService<IContentService>();
        var page = contents.Create(name, parent, alias);
        page.TemplateId = template ?? services.GetRequiredService<IContentTypeService>().Get(alias)!.DefaultTemplate!.Id;
        page.SetCultureName(name, "en");
        page.SetValue(ApplicationStarter.BlockPropertyAlias, Blocks(marker), "en");
#pragma warning disable CS0618
        Assert.True(contents.Save(page).Success);
        Assert.True(contents.Publish(page, ["en"]).Success);
#pragma warning restore CS0618
        return page;
    }
}
