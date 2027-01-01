using System.Net;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core.Models.ContentEditing;
using Umbraco.Cms.Core.Services;

namespace UmbracoAppHost.Tests;

/// <summary>What an anonymous visitor gets for an unknown address, a failed request and a theme's files.</summary>
[Collection("Umbraco hosts")]
public sealed class VisitorResponseTests
{
    [Fact]
    public async Task Unknown_addresses_failures_and_static_files_answer_as_the_site()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var site = await TestSite.StartAsync(new TestSiteOptions
        {
            Application = typeof(Program).Assembly, VirtualPath = "/portal", EnvironmentName = "Production",
            ConfigureApp = app => app.Map("/__tests/fault", void () => throw new InvalidOperationException("secret detail")),
        }, ct);
        using var browser = site.CreateClient();
        browser.DefaultRequestHeaders.Accept.ParseAdd("text/html");

        // No language is known here, so the page speaks every language, in the first site's theme and with a way back.
        var unknown = await NotFoundAsync("/portal/an-old-bookmark");
        Assert.Contains("<title>Page not found / Page introuvable", unknown);
        Assert.Contains("<section lang=\"en\">", unknown);
        Assert.Contains("<section lang=\"fr\">", unknown);
        Assert.Equal(2, unknown.Split("<h1").Length - 1);
        Assert.Contains("href=\"/portal/", unknown);

        using (var scope = site.CreateScope())
        {
            var contents = scope.ServiceProvider.GetRequiredService<IContentService>();
            var demo = contents.GetRootContent().Single(page => page.Name == "Website theme demo");
            // Umbraco follows a domain only once its page is published in that language.
            demo.SetCultureName("Démonstration", "fr");
            Assert.True(contents.Save(demo).Success);
            Assert.True(contents.Publish(demo, ["en", "fr"]).Success);
            var members = contents.Create("Members", demo.Id, "webPage");
            members.SetCultureName("Members", "en");
            members.TemplateId = (await scope.ServiceProvider.GetRequiredService<ITemplateService>().GetAsync("AppBlocks"))!.Id;
            Assert.True(contents.Save(members).Success);
            Assert.True(contents.Publish(members, ["en"]).Success);
            Assert.True((await scope.ServiceProvider.GetRequiredService<IDomainService>().UpdateDomainsAsync(demo.Key, new DomainsUpdateModel
            {
                DefaultIsoCode = "en",
                Domains = [new DomainModel { DomainName = "/en", IsoCode = "en" }, new DomainModel { DomainName = "/fr", IsoCode = "fr" }],
            })).Success);
        }
        var french = await NotFoundAsync("/portal/fr/inconnue");
        Assert.Contains("<html dir=\"ltr\" lang=\"fr\"", french);
        Assert.Contains("<title>Page introuvable", french);
        Assert.DoesNotContain("Page not found", french);
        Assert.Contains("<a href=\"/portal/fr/\">Page d&#x2019;accueil</a>", french);

        // A page without a French version answers at its French address, marked as the English it is.
        var borrowed = await browser.GetStringAsync("/portal/fr/website-authoring/", ct);
        Assert.Contains("Cette page n&#x2019;est pas disponible en fran&#xE7;ais.", borrowed);
        Assert.Contains("<article class=\"site-article\" lang=\"en\">", borrowed);
        var own = await browser.GetStringAsync("/portal/en/website-authoring/", ct);
        Assert.Contains("<article class=\"site-article\">", own);
        Assert.DoesNotContain("site-notice", own);

        // The site map lists the public pages in the languages they have, and neither the sign-in page nor the sample's data sources.
        var map = XDocument.Parse(await browser.GetStringAsync("/portal/sitemap.xml", ct)).Descendants().Where(element => element.Name.LocalName == "loc").Select(element => new Uri(element.Value).AbsolutePath).ToArray();
        Assert.Contains("/portal/en/website-authoring/", map);
        Assert.Contains("/portal/fr/", map);
        Assert.DoesNotContain("/portal/fr/website-authoring/", map);
        Assert.DoesNotContain(map, address => address.Contains("sign-in") || address.Contains("members") || address.Contains("data-sources"));

        // A member page of a site without a sign-in page of its own shows AppHost's form.
        using (var scope = site.CreateScope())
        {
            var contents = scope.ServiceProvider.GetRequiredService<IContentService>();
            var demo = contents.GetRootContent().Single(page => page.Name == "Website theme demo");
            demo.SetValue("signInPage", null);
            Assert.True(contents.Save(demo).Success);
            Assert.True(contents.Publish(demo, ["en", "fr"]).Success);
        }
        Assert.Contains("name=\"loginModel.Username\"", await browser.GetStringAsync("/portal/en/members/", ct));

        using (var failed = await browser.GetAsync("/portal/__tests/fault", ct))
        {
            var html = await failed.Content.ReadAsStringAsync(ct);
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
            Assert.Contains("Something went wrong", html);
            Assert.Contains("href=\"/portal/\"", html);
            Assert.DoesNotContain("secret detail", html);
        }
        using (var api = site.CreateClient())
        using (var failed = await api.GetAsync("/portal/__tests/fault", ct))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
            Assert.Empty(await failed.Content.ReadAsByteArrayAsync(ct));
        }

        browser.DefaultRequestHeaders.AcceptEncoding.ParseAdd("br");
        const string asset = "/portal/api/reports/ui/ir.js";
        using (var plain = await browser.GetAsync(asset, ct))
        {
            Assert.Equal("br", Assert.Single(plain.Content.Headers.ContentEncoding));
            Assert.NotEqual(TimeSpan.FromDays(365), plain.Headers.CacheControl?.MaxAge);
        }
        using (var versioned = await browser.GetAsync(asset + "?v=47DEQpj8HBSa-_TImW-5JCeuQeRkm5NMpJWZG3hSuFU", ct))
            Assert.Equal(TimeSpan.FromDays(365), versioned.Headers.CacheControl?.MaxAge);
        // A page is never compressed here: its size could then tell what it holds.
        using (var page = await browser.GetAsync("/portal/en/", ct)) Assert.Empty(page.Content.Headers.ContentEncoding);

        async Task<string> NotFoundAsync(string address)
        {
            using var response = await browser.GetAsync(address, ct);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            return await response.Content.ReadAsStringAsync(ct);
        }
    }
}
