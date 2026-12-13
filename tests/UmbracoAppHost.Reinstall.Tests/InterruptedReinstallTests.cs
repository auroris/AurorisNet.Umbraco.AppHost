namespace UmbracoAppHost.Reinstall.Tests;

// These cases share ReinstallAccountTests' round trip. They live in their own class so that a test run can give them
// a process of their own: together the two classes take over twenty minutes on a CI runner.
[Collection("Umbraco hosts")]
[OwnInstall]
public sealed class InterruptedReinstallTests
{
    [Theory]
    [InlineData("BeforeCommit")]
    [InlineData("AfterDrop")]
    [InlineData("BeforeRecord")]
    [InlineData("AfterRecord")]
    public Task Interrupted_sqlite_reinstall_resumes_from_the_database(string step) => ReinstallAccountTests.RoundTrip(false, crash: step);

    [Fact]
    public Task A_corrected_release_is_staged_after_a_partial_install() => ReinstallAccountTests.RoundTrip(false, crash: "BeforeRecord", corrected: true);
}
