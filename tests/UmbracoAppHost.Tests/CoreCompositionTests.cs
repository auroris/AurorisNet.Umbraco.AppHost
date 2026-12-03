using AurorisNet.AppBlocks.Attachments;
using AurorisNet.AppBlocks.Documents;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Models.PublishedContent;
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
