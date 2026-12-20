using Microsoft.Extensions.Configuration;
using UmbracoAppHost.Hosting;

namespace UmbracoAppHost.Tests;

public sealed class HostExportTests
{
    /// <summary>
    /// A release is put together from the host's saved export. Taking the instance's working folder for it would feed a
    /// site its own edits back as the release's.
    /// </summary>
    [Fact]
    public void The_host_export_is_the_configured_folder_unless_it_is_switched_off_missing_or_the_working_folder_itself()
    {
        var root = Directory.CreateTempSubdirectory("host-export-");
        try
        {
            var content = root.CreateSubdirectory("content").FullName;
            var project = root.CreateSubdirectory("project").FullName;
            var working = Path.Combine(content, "instance", "uSync");

            // Without a setting it is the uSync folder beside the host's files, when there is one.
            Assert.Null(USyncFiles.HostExport(Settings(), content, working));
            var beside = Directory.CreateDirectory(Path.Combine(content, "uSync")).FullName;
            Assert.Equal(beside, USyncFiles.HostExport(Settings(), content, working));
            Assert.Null(USyncFiles.HostExport(Settings((USyncFiles.HostExportSetting, "")), content, working));

            // A relative setting is relative to the project, which a test site keeps apart from its content root.
            var export = Directory.CreateDirectory(Path.Combine(project, "export")).FullName;
            Assert.Null(USyncFiles.HostExport(Settings((USyncFiles.HostExportSetting, "export")), content, working));
            Assert.Equal(export, USyncFiles.HostExport(Settings((AppHostProject.RootSetting, project), (USyncFiles.HostExportSetting, "export/")), content, working));
            Assert.Equal(export, USyncFiles.HostExport(Settings((USyncFiles.HostExportSetting, export)), content, working));

            Directory.CreateDirectory(working);
            Assert.Null(USyncFiles.HostExport(Settings((USyncFiles.HostExportSetting, working)), content, working));
            Assert.Null(USyncFiles.HostExport(Settings((USyncFiles.HostExportSetting, working + Path.DirectorySeparatorChar)), content, working + Path.DirectorySeparatorChar));
            Assert.Null(USyncFiles.HostExport(Settings((USyncFiles.HostExportSetting, Path.Combine("instance", "uSync"))), content, working));
        }
        finally { root.Delete(recursive: true); }
    }

    private static IConfiguration Settings(params (string Key, string? Value)[] settings)
        => new ConfigurationBuilder().AddInMemoryCollection(settings.Select(setting => KeyValuePair.Create(setting.Key, setting.Value))).Build();
}
