using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Models.ContentEditing;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Services;
using Umbraco.Extensions;
using UmbracoAppHost.Hosting;
using File = System.IO.File;

namespace UmbracoAppHost.Reinstall.Tests;

[Collection("Umbraco hosts")]
[OwnInstall]
public sealed class DraftReinstallTests
{
    /// <summary>Cancels publishing a page of this name, as an application's own check can.</summary>
    private sealed class RefusePublishing : INotificationHandler<ContentPublishingNotification>
    {
        internal static string? Name { get; set; }
        public void Handle(ContentPublishingNotification notification)
        {
            if (Name is not null && notification.PublishedEntities.Any(page => page.Name == Name)) notification.Cancel = true;
        }
    }

    /// <summary>An application whose form refuses a page until the application has installed its own list of values at start.</summary>
    private sealed class LateApplication : INotificationHandler<ContentPublishingNotification>, INotificationHandler<UmbracoApplicationStartedNotification>
    {
        internal static bool Ready { get; set; }
        public void Handle(ContentPublishingNotification notification)
        {
            if (!Ready && notification.PublishedEntities.Any(page => page.Name!.StartsWith("Application"))) notification.Cancel = true;
        }
        public void Handle(UmbracoApplicationStartedNotification notification) => Ready = true;
    }

    [Fact]
    public Task Sqlite_reinstall_keeps_the_approved_page_public_and_the_draft_waiting() => RoundTrip(null);

    [LocalDbFact]
    public async Task Sql_server_reinstall_keeps_the_approved_page_public_and_the_draft_waiting()
    {
        const string server = @"Server=(localdb)\MSSQLLocalDB;Integrated Security=true;Connect Timeout=90;TrustServerCertificate=true;Pooling=false";
        var database = "apphost_drafts_" + Guid.NewGuid().ToString("N");
        using var master = new SqlConnection(server + ";Database=master");
        master.Open();
        using var command = master.CreateCommand();
        command.CommandText = $"CREATE DATABASE [{database}]";
        command.ExecuteNonQuery();
        try { await RoundTrip(server + ";Database=" + database); }
        finally
        {
            command.CommandText = $"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]";
            command.ExecuteNonQuery();
        }
    }

    private static async Task RoundTrip(string? sqlServer)
    {
        var ct = TestContext.Current.CancellationToken;
        var temp = Directory.CreateTempSubdirectory("apphost-draft-reinstall-");
        try
        {
            var export = Path.Combine(temp.FullName, "project-export");
            var template = ReinstallFiles.Compose(ReferenceFoundation.Libraries, null, Path.Combine(temp.FullName, "unused"), [])
                .Files.Single(f => f.Path == "ContentTypes/reportpage.config").Xml;
            // An invariant page type and a Library element, each with one text property.
            WriteTextType(export, template, "draftNote", element: false);
            WriteTextType(export, template, "draftSnippet", element: true);
            string? interrupt = null;
            var protection = new EphemeralDataProtectionProvider();
            var options = new TestSiteOptions {
                Application = typeof(Program).Assembly, Root = Path.Combine(temp.FullName, "site"), UseInstallSnapshot = false,
                InstallTimeout = TimeSpan.FromMinutes(sqlServer is null ? 3 : 8),
                Settings = { [USyncFiles.HostExportSetting] = export, ["uSync:Settings:ExportOnSave"] = "All" },
                ConfigureBuilder = builder =>
                {
                    builder.Services.AddSingleton<IDataProtectionProvider>(protection);
                    builder.Services.AddSingleton(new ReinstallTestHook(step => step == interrupt ? throw new IOException("Interrupted at " + step) : Task.CompletedTask));
                    builder.Services.AddTransient<INotificationHandler<ContentPublishingNotification>, RefusePublishing>();
                    builder.Services.AddTransient<INotificationHandler<ContentPublishingNotification>, LateApplication>();
                    builder.Services.AddTransient<INotificationHandler<UmbracoApplicationStartedNotification>, LateApplication>();
                },
            };
            if (sqlServer is not null)
            {
                options.Settings["ConnectionStrings:umbracoDbDSN"] = sqlServer;
                options.Settings["ConnectionStrings:umbracoDbDSN_ProviderName"] = "Microsoft.Data.SqlClient";
            }

            Guid home, edited, waiting, englishOnly, never, invariant, invariantNever, refused, element, shipped, application, applicationDraft, renamed;
            string shippedName;
            // The draft waits for a release date, until which Umbraco refuses to publish the page.
            var release = new DateTime(2099, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            await using (var before = await TestSite.StartAsync(options, ct))
            {
                using var scope = before.CreateScope();
                var services = scope.ServiceProvider;
                var contents = services.GetRequiredService<IContentService>();
                var templates = services.GetRequiredService<ITemplateService>();
                IContent Page(string name, string? french, int parent)
                {
                    var page = contents.Create(name, parent, "webPage");
                    page.TemplateId = services.GetRequiredService<IContentTypeService>().Get("webPage")!.DefaultTemplate!.Id;
                    foreach (var (culture, text) in new[] { ("en", name), ("fr", french) })
                    {
                        if (text is null) continue;
                        page.SetCultureName(text, culture);
                        page.SetValue("title", text + " title", culture);
                    }
                    Assert.True(contents.Save(page).Success);
                    return page;
                }
                void Publish(IContent page, params string[] cultures)
                {
                    Assert.True(contents.Save(page).Success);
                    Assert.True(contents.Publish(page, cultures).Success);
                }

                var root = Page("Home", "Accueil", Constants.System.Root);
                Publish(root, "en", "fr");
                home = root.Key;
                Assert.True((await services.GetRequiredService<IDomainService>().UpdateDomainsAsync(home, new DomainsUpdateModel {
                    DefaultIsoCode = "en", Domains = [new() { DomainName = "/en", IsoCode = "en" }, new() { DomainName = "/fr", IsoCode = "fr" }],
                })).Success);

                // Edited and published again in both languages, with nothing waiting.
                var page = Page("Edited", "Modifiée", root.Id);
                Publish(page, "en", "fr");
                page.SetValue("title", "Edited title 2", "en");
                page.SetValue("title", "Titre modifié 2", "fr");
                Publish(page, "en", "fr");
                edited = page.Key;

                // Approved in both languages, then a draft of the French title and name, the shared CSS and the template.
                page = Page("Waiting", "En attente", root.Id);
                page.SetValue("css", ".approved{color:green}");
                Publish(page, "en", "fr");
                page.SetValue("title", "Titre non approuvé", "fr");
                page.SetCultureName("Nom non approuvé", "fr");
                page.SetValue("css", ".unapproved{color:red}");
                page.TemplateId = (await templates.GetAsync("AppMemberPage"))!.Id;
                Assert.True(contents.Save(page, null, ContentScheduleCollection.CreateWithEntry("fr", release, null)).Success);
                waiting = page.Key;

                // English is public. The French text has never been published, and English has a draft.
                page = Page("English only", "Français jamais publié", root.Id);
                Publish(page, "en");
                page.SetValue("title", "Unapproved English", "en");
                Assert.True(contents.Save(page).Success);
                englishOnly = page.Key;

                never = Page("Never published", "Jamais publiée", root.Id).Key;

                IContent Note(string name, string text)
                {
                    var created = contents.Create(name, Constants.System.Root, "draftNote");
                    created.SetValue("text", text);
                    Assert.True(contents.Save(created).Success);
                    return created;
                }
                page = Note("Note", "Approved note");
                Publish(page, "*");
                page.SetValue("text", null);
                page.Name = "Renamed note";
                Assert.True(contents.Save(page).Success);
                invariant = page.Key;
                invariantNever = Note("Private note", "Private text").Key;
                page = Note("Refused", "Approved but refused later");
                Publish(page, "*");
                page.SetValue("text", "Unapproved and refused");
                page.Name = "Refused draft";
                Assert.True(contents.Save(page).Success);
                refused = page.Key;

                page = Page("Application", "Demande", root.Id);
                Publish(page, "en", "fr");
                application = page.Key;
                page = Note("Application note", "Approved application");
                Publish(page, "*");
                page.SetValue("text", "Unapproved application");
                Assert.True(contents.Save(page).Success);
                applicationDraft = page.Key;

                // Umbraco remembers an address below a domain by the id of the page the domain is set on.
                page = Page("New name", "Nouveau nom", root.Id);
                Publish(page, "en", "fr");
                var redirects = services.GetRequiredService<IRedirectUrlService>();
                redirects.RegisterWithStatus($"{root.Id}/old-name", page.Key, "en");
                redirects.RegisterWithStatus("/outside-the-domain", page.Key, null);
                renamed = page.Key;

                var elements = services.GetRequiredService<IElementService>();
                var library = new Element("Snippet", services.GetRequiredService<IContentTypeService>().Get("draftSnippet")!);
                library.SetValue("text", "Approved snippet");
                Assert.True(elements.Save(library).Success);
                Assert.True(elements.Publish(library, ["*"]).Success);
                library.SetValue("text", "Unapproved snippet");
                Assert.True(elements.Save(library).Success);
                element = library.Key;

                // The release replaces its own pages, drafts included.
                page = contents.GetRootContent().First(node => node.ContentType.Alias == "dataSources" || node.Name == "Data sources");
                shipped = page.Key;
                shippedName = page.Name!;
                page.Name = "Unapproved name of a shipped page";
                Assert.True(contents.Save(page).Success);

                Assert.Contains("Titre non approuvé", Exported(before.USyncFolder, waiting));
                Assert.Contains("En attente title", await Get(before, "/fr/en-attente/"));
            }

            LateApplication.Ready = false;
            await Expire(sqlServer ?? $"Data Source={Path.Combine(temp.FullName, "site", "umbraco.db")};Pooling=False", sqlServer is not null, ct);
            // A first attempt that stops after the drafts are back must leave them for the next one.
            interrupt = "BeforeRecord";
            await Assert.ThrowsAnyAsync<Exception>(() => TestSite.StartAsync(options, ct));
            Assert.Contains("Titre non approuvé", Exported(Path.Combine(temp.FullName, "site", "instance", "uSync"), waiting));
            interrupt = null;
            RefusePublishing.Name = "Refused";
            LateApplication.Ready = false;

            await using (var after = await TestSite.StartAsync(options, ct))
            {
                using var scope = after.CreateScope();
                var services = scope.ServiceProvider;
                var contents = services.GetRequiredService<IContentService>();

                var page = contents.GetById(edited)!;
                Assert.Equal(["Edited title 2", "Titre modifié 2"], Values(page, "title", published: true));
                Assert.Equal(["Edited title 2", "Titre modifié 2"], Values(page, "title", published: false));
                Assert.Equal(["en", "fr"], page.PublishedCultures.Order());
                Assert.False(page.Edited);

                page = contents.GetById(waiting)!;
                Assert.Equal(["en", "fr"], page.PublishedCultures.Order());
                Assert.Equal(["Waiting title", "En attente title"], Values(page, "title", published: true));
                Assert.Equal(["Waiting title", "Titre non approuvé"], Values(page, "title", published: false));
                Assert.Equal(".approved{color:green}", page.GetValue<string>("css", published: true));
                Assert.Equal(".unapproved{color:red}", page.GetValue<string>("css"));
                Assert.Equal("En attente", page.GetPublishName("fr"));
                Assert.Equal("Nom non approuvé", page.GetCultureName("fr"));
                Assert.Equal("Waiting", page.GetPublishName("en"));
                Assert.True(page.Edited);
                var scheduled = Assert.Single(contents.GetContentScheduleByContentId(page.Id).FullSchedule);
                Assert.Equal(("fr", release, ContentScheduleAction.Release), (scheduled.Culture, scheduled.Date.ToUniversalTime(), scheduled.Action));
                var templates = services.GetRequiredService<ITemplateService>();
                Assert.Equal((await templates.GetAsync("AppMemberPage"))!.Id, page.TemplateId);
                // Umbraco fills in the published template only when it loads a list of pages.
                Assert.Equal((await templates.GetAsync("WebPage"))!.Id, contents.GetPagedChildren(page.ParentId, 0, 100, out _, null, null, null).Single(child => child.Key == waiting).PublishTemplateId);
                var html = await Get(after, "/fr/en-attente/");
                Assert.Contains("En attente title", html);
                Assert.Contains(".approved{color:green}", html);
                Assert.DoesNotContain("non approuvé", html);
                Assert.Contains("Waiting title", await Get(after, "/en/waiting/"));

                page = contents.GetById(englishOnly)!;
                Assert.Equal(["en"], page.PublishedCultures);
                Assert.Equal("English only title", page.GetValue<string>("title", "en", published: true));
                Assert.Equal(["Unapproved English", "Français jamais publié title"], Values(page, "title", published: false));

                page = contents.GetById(never)!;
                Assert.False(page.Published);
                Assert.Equal(["Never published title", "Jamais publiée title"], Values(page, "title", published: false));

                page = contents.GetById(invariant)!;
                Assert.True(page.Published);
                Assert.Equal("Approved note", page.GetValue<string>("text", published: true));
                Assert.True(string.IsNullOrEmpty(page.GetValue<string>("text")));
                Assert.Equal("Note", page.PublishName);
                Assert.Equal("Renamed note", page.Name);
                Assert.False(contents.GetById(invariantNever)!.Published);

                var library = services.GetRequiredService<IElementService>().GetById(element)!;
                Assert.True(library.Published);
                Assert.Equal("Approved snippet", library.GetValue<string>("text", published: true));
                Assert.Equal("Unapproved snippet", library.GetValue<string>("text"));

                // The application was not there at the import. Its pages are public again once it has started.
                page = contents.GetById(application)!;
                Assert.Equal(["en", "fr"], page.PublishedCultures.Order());
                page = contents.GetById(applicationDraft)!;
                Assert.Equal("Approved application", page.GetValue<string>("text", published: true));
                Assert.Equal("Unapproved application", page.GetValue<string>("text"));

                var redirects = services.GetRequiredService<IRedirectUrlService>();
                var homeId = contents.GetById(home)!.Id;
                Assert.Equal(["/outside-the-domain", $"{homeId}/old-name"], redirects.GetContentRedirectUrls(renamed).Select(redirect => redirect.Url).Order());
                Assert.Equal(2, redirects.GetAllRedirectUrls(0, 10, out _).Count());
                using (var client = after.CreateClient(allowRedirects: false))
                using (var response = await after.GetPageAsync(client, "/en/old-name/"))
                    Assert.Equal("/en/new-name/", response.Headers.Location?.OriginalString);

                Assert.Equal(shippedName, contents.GetById(shipped)!.Name);

                // An approved version that cannot be published again leaves the page unpublished, not its draft public.
                page = contents.GetById(refused)!;
                Assert.False(page.Published);
                Assert.Equal("Unapproved and refused", page.GetValue<string>("text"));
                Assert.Equal("Refused draft", page.Name);
                await using var db = await services.GetRequiredService<ReinstallDatabase>().OpenAsync(ct);
                var record = await ReinstallDatabase.ReadAsync(db!, await ReinstallDatabase.TableNamesAsync(db!, ct), ct);
                Assert.Contains(refused.ToString(), Assert.Single(record!.Report!.UnpublishedPages));
                Assert.DoesNotContain(record.Report.FailedImports, item => item.Contains(invariant.ToString(), StringComparison.OrdinalIgnoreCase));
                Assert.Null(record.Accounts);
                // The next upgrade reads the working folder, which still holds the drafts.
                Assert.Contains("Titre non approuvé", Exported(after.USyncFolder, waiting));
            }
        }
        finally
        {
            RefusePublishing.Name = null;
            LateApplication.Ready = false;
            SiteContentReinstallTests.DeleteTestSite(temp);
        }
    }

    private static string?[] Values(IContent page, string alias, bool published)
        => [page.GetValue<string>(alias, "en", published: published), page.GetValue<string>(alias, "fr", published: published)];

    private static async Task<string> Get(TestSite site, string path)
    {
        using var client = site.CreateClient(allowRedirects: true);
        using var response = await site.GetPageAsync(client, path);
        var html = System.Net.WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        Assert.True(response.IsSuccessStatusCode, $"{path} returned {(int)response.StatusCode}: {html}");
        return html;
    }

    private static string Exported(string folder, Guid key) => Directory.EnumerateFiles(Path.Combine(folder, "Content"), "*.config", SearchOption.AllDirectories)
        .Where(file => (Guid?)XElement.Load(file).Attribute("Key") == key).Select(File.ReadAllText).Single();

    private static async Task Expire(string connection, bool sqlServer, CancellationToken ct)
    {
        await using System.Data.Common.DbConnection db = sqlServer ? new SqlConnection(connection) : new SqliteConnection(connection);
        await db.OpenAsync(ct);
        await using var command = db.CreateCommand();
        command.CommandText = "UPDATE appHostInstallation SET release = NULL WHERE id = 1";
        Assert.Equal(1, await command.ExecuteNonQueryAsync(ct));
    }

    private static void WriteTextType(string export, XElement template, string alias, bool element)
    {
        var file = SiteContentReinstallTests.WriteType(export, template, alias);
        var type = XElement.Load(file);
        if (element)
        {
            type.Element("Info")!.SetElementValue("IsElement", true);
            type.Element("Info")!.SetElementValue("AllowedInLibrary", true);
        }
        var property = new XElement(template.Element("GenericProperties")!.Elements().Single());
        property.SetElementValue("Key", Guid.NewGuid());
        property.SetElementValue("Alias", "text");
        property.SetElementValue("Name", "Text");
        type.Element("GenericProperties")!.Add(property);
        var tab = new XElement(template.Element("Tabs")!.Elements().Single());
        tab.SetElementValue("Key", Guid.NewGuid());
        type.Element("Tabs")!.Add(tab);
        type.Save(file);
    }
}
