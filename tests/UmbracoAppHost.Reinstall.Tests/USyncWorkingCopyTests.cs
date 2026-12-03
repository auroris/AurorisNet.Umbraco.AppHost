using System.Security.Cryptography;
using System.Xml.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using UmbracoAppHost.Hosting;

namespace UmbracoAppHost.Reinstall.Tests;

public sealed class USyncWorkingCopyTests
{
    [Fact]
    public void A_disabled_plugins_physical_file_becomes_a_host_override_only_after_an_edit()
    {
        var root = Directory.CreateTempSubdirectory("apphost-inventory-");
        try
        {
            var export = Directory.CreateDirectory(Path.Combine(root.FullName, "export"));
            var dictionary = Directory.CreateDirectory(Path.Combine(export.FullName, "Dictionary"));
            const string relative = "Dictionary/probe.config";
            var file = Path.Combine(dictionary.FullName, "probe.config");
            var key = Guid.NewGuid();
            var item = new XElement("Dictionary", new XAttribute("Key", key), new XAttribute("Alias", "probe"),
                new XElement("Translations", new XElement("Translation", new XAttribute("Language", "en"), "Plugin")));
            item.Save(file);
            var originalHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
            File.WriteAllText(Path.Combine(export.FullName, ".apphost-plugin.files"), $"{originalHash}\t{relative}");

            var pristine = Path.Combine(root.FullName, "pristine");
            Assert.DoesNotContain(ReinstallFiles.Compose([], export.FullName, pristine, []).Files, f => f.Item.Key == key);
            ReinstallFiles.EnsureWorkingCopy([], pristine, export.FullName, NullLogger.Instance, []);
            Assert.False(File.Exists(Path.Combine(pristine, relative)));

            item.Descendants("Translation").Single().Value = "Host";
            item.Save(file);
            var edited = Path.Combine(root.FullName, "edited");
            var composed = Assert.Single(ReinstallFiles.Compose([], export.FullName, edited, []).Files);
            Assert.Equal("Host", composed.Xml.Descendants("Translation").Single().Value);
            ReinstallFiles.EnsureWorkingCopy([], edited, export.FullName, NullLogger.Instance, []);
            Assert.Equal("Host", XElement.Load(Path.Combine(edited, relative)).Descendants("Translation").Single().Value);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task Interrupted_and_overlapping_copies_preserve_site_files_and_finish_the_export()
    {
        var root = Directory.CreateTempSubdirectory("usync-copy-");
        try
        {
            var working = Path.Combine(root.FullName, "working");
            var export = Path.Combine(root.FullName, "export");
            var marker = Path.Combine(working, "usync.config");
            void Copy() => ReinstallFiles.EnsureWorkingCopy(ReferenceFoundation.Assemblies, working, export, NullLogger.Instance, []);

            // The host export is unavailable on the first attempt, after the packaged files were copied.
            Assert.Throws<DirectoryNotFoundException>(Copy);
            Assert.False(File.Exists(marker));
            var siteFile = Path.Combine(working, "Templates", "websitehome.config");
            Assert.True(File.Exists(siteFile));
            File.WriteAllText(siteFile, "<site-edit />");

            Directory.CreateDirectory(export);
            File.WriteAllText(Path.Combine(export, "host.config"), "<host />");
            await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(Copy)));

            Assert.Equal("<site-edit />", File.ReadAllText(siteFile));
            Assert.Equal("<host />", File.ReadAllText(Path.Combine(working, "host.config")));
            Assert.Equal("uSync", System.Xml.Linq.XElement.Load(marker).Name.LocalName);
        }
        finally { root.Delete(recursive: true); }
    }
}
