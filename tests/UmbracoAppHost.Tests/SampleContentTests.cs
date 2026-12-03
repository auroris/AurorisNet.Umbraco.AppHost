using System.Xml.Linq;
using UmbracoAppHost.Hosting;

namespace UmbracoAppHost.Tests;

public sealed class SampleContentTests
{
    /// <summary>The child data sources used by the reference samples.</summary>
    private static readonly string[] SampleDataSources =
        ["/DataSources/Orders", "/DataSources/Orderslines", "/DataSources/OrdersPrintRows", "/DataSources/Ordersreport", "/DataSources/Orderregionchoices", "/DataSources/Orderstatuschoices",
            "/DataSources/Ordersschedulerows", "/DataSources/Ordersschedulebars", "/DataSources/Ordersschedule"];

    [Fact]
    public void The_library_export_ships_no_sample_content_and_the_sample_host_ships_all_of_it()
    {
        var libraryFiles = Directory.EnumerateFiles(Path.Combine(ApplicationStarter.Export, "Content"), "*.config").Select(XElement.Load).ToList();
        Assert.All(libraryFiles, file => Assert.False(SampleContent.IsSample(file), file.Element("Info")!.Element("Path")!.Value));
        Assert.Equal(["/DataSources", "/DataSources/Recentlychangedpagesreport"], libraryFiles.Select(file => file.Element("Info")!.Element("Path")!.Value).Order(StringComparer.Ordinal));

        var sampleFiles = Directory.EnumerateFiles(Path.Combine(ApplicationStarter.SampleExport, "Content"), "*.config").Select(XElement.Load).ToList();
        static bool Under(string path, string root) => path == root || path.StartsWith(root + "/", StringComparison.Ordinal);
        // The host supplies its children's parent even when the Reports composer is disabled.
        var parent = Assert.Single(sampleFiles, file => (string?)file.Element("Info")?.Element("Path") == "/DataSources");
        var reportsParent = Assert.Single(libraryFiles, file => (string?)file.Element("Info")?.Element("Path") == "/DataSources");
        Assert.True(XNode.DeepEquals(reportsParent, parent));
        var samples = sampleFiles.Except([parent]).ToArray();
        Assert.All(samples, file =>
        {
            var path = file.Element("Info")!.Element("Path")!.Value;
            Assert.True(Under(path, "/SampleApplication") || Under(path, "/WebsiteThemeDemo") || SampleDataSources.Contains(path), path);
            Assert.True(SampleContent.IsSample(file), path);
        });
        Assert.Equal(samples.Select(file => Guid.Parse(file.Attribute("Key")!.Value)).Order(), SampleContent.Keys.Order());
    }
}
