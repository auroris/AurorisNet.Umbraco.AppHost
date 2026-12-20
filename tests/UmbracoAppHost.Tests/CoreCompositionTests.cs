using AurorisNet.AppBlocks.Attachments;
using AurorisNet.AppBlocks.Documents;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Manifest;
using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Infrastructure.Manifest;
using Umbraco.Community.BlockPreview.Controllers;
using Umbraco.Extensions;
using UmbracoAppHost.Themes;

namespace UmbracoAppHost.Tests;

[Collection("Umbraco hosts")]
public sealed class CoreCompositionTests
{
    [Theory]
    [InlineData(null, "AttachmentsDb")]
    [InlineData("ArchiveStore", "ArchiveStore")]
    [InlineData("AppBlocksDb", "AppBlocksDb")]
    public void The_host_can_select_attachment_storage_before_composition(string? connection, string expected)
    {
        var builder = CreateBuilder();
        if (connection is not null)
            builder.Services.Configure<AttachmentSettings>(settings => settings.Connection = connection);
        AddCore(builder);
        using var provider = builder.Services.BuildServiceProvider();
        Assert.Equal(expected, provider.GetRequiredService<IOptions<AttachmentSettings>>().Value.Connection);
    }

    [Fact]
    public async Task Core_without_a_theme_uses_the_document_engines_configured_presentation()
    {
        var builder = CreateBuilder();
        builder.Configuration[DocumentPresentation.PrintStylesheetSetting] = "/documents/print.css";
        AddCore(builder);
        using var provider = builder.Services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var presentation = scope.ServiceProvider.GetRequiredService<IDocumentPresentationProvider>();
        Assert.Equal(new DocumentPresentation(PrintStylesheet: "/documents/print.css"),
            await presentation.ResolveAsync(null!, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void A_host_document_provider_wins_even_with_a_site_theme()
    {
        var builder = CreateBuilder();
        var host = new HostPresentation();
        builder.Services.AddSingleton<IDocumentPresentationProvider>(host);
        builder.Services.AddSingleton(new SiteTheme("host", "Main", "SignIn"));
        AddCore(builder);
        using var provider = builder.Services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        Assert.Same(host, scope.ServiceProvider.GetRequiredService<IDocumentPresentationProvider>());
    }

    /// <summary>
    /// A plugin that is left out takes its companion package's controllers and backoffice manifest with it. A host that
    /// sets the companion up itself says so, and keeps both; the manifests of the plugins it left out still go.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_left_out_plugins_companion_goes_with_it_unless_the_host_keeps_it(bool kept)
    {
        var builder = CreateBuilder();
        var companion = typeof(BlockPreviewApiController).Assembly;
        builder.Services.AddControllersWithViews().AddApplicationPart(companion);
        builder.Services.AddSingleton<IPackageManifestReader>(new Manifests("Umbraco.Community.BlockPreview", "AppHost.Pages", "Another.Package"));
        if (kept) builder.Services.KeepAppHostCompanion<BlockPreviewApiController>();
        AddCore(builder);

        var parts = ((ApplicationPartManager)builder.Services.Last(service => service.ServiceType == typeof(ApplicationPartManager)).ImplementationInstance!)
            .ApplicationParts.OfType<AssemblyPart>().Select(part => part.Assembly).ToArray();
        Assert.Equal(kept, parts.Contains(companion));
        Assert.Contains(typeof(UmbracoAppHostExtensions).Assembly, parts);

        // The reader registered first is still the first, wrapped where it stood.
        using var provider = builder.Services.BuildServiceProvider();
        var registration = builder.Services.First(service => !service.IsKeyedService && service.ServiceType == typeof(IPackageManifestReader));
        var reader = (IPackageManifestReader)(registration.ImplementationInstance ?? registration.ImplementationFactory!(provider));
        string[] expected = kept ? ["Umbraco.Community.BlockPreview", "Another.Package"] : ["Another.Package"];
        Assert.Equal(expected, (await reader.ReadPackageManifestsAsync()).Select(manifest => manifest.Name));
    }

    private sealed class Manifests(params string[] names) : IPackageManifestReader
    {
        public Task<IEnumerable<PackageManifest>> ReadPackageManifestsAsync()
            => Task.FromResult(names.Select(name => new PackageManifest { Name = name, Extensions = [] }));
    }

    private static WebApplicationBuilder CreateBuilder()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration[TestSite.RunnerAssemblyExclusionSetting] = "xunit.";
        return builder;
    }

    private static void AddCore(WebApplicationBuilder builder) =>
        builder.CreateUmbracoBuilder().AddBackOffice().AddWebsite().AddUmbracoAppHost(builder.Configuration).Build();

    private sealed class HostPresentation : IDocumentPresentationProvider
    {
        public Task<DocumentPresentation> ResolveAsync(IPublishedContent page, CancellationToken cancellationToken)
            => Task.FromResult(new DocumentPresentation("host"));
    }
}
