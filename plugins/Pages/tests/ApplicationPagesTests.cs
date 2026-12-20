using UmbracoAppHost.Application;

namespace UmbracoAppHost.Pages.Tests;

public sealed class ApplicationPagesTests
{
    /// <summary>
    /// A code-first site finds its pages by these keys on every start, so a key that changed between releases would
    /// install every page a second time.
    /// </summary>
    [Fact]
    public void A_page_key_is_the_same_for_the_same_scope_and_name_in_every_release()
    {
        Assert.Equal(Guid.Parse("7c8b3b17-326f-35e5-8a86-f662a2675380"), ApplicationPages.Key("orders", "Home"));
        Assert.Equal(ApplicationPages.Key("orders", "Home"), ApplicationPages.Key("orders", "Home"));
        Assert.NotEqual(ApplicationPages.Key("orders", "Home"), ApplicationPages.Key("orders", "home"));
        Assert.NotEqual(ApplicationPages.Key("orders", "Home"), ApplicationPages.Key("invoices", "Home"));
        // The scope and the name are two parts: moving a letter from one to the other names another page.
        Assert.NotEqual(ApplicationPages.Key("orders", "Home"), ApplicationPages.Key("order", "sHome"));
    }

    [Theory]
    [InlineData("", "Home")]
    [InlineData("  ", "Home")]
    [InlineData("orders", "")]
    [InlineData("orders", " ")]
    public void A_page_key_needs_a_scope_and_a_name(string scope, string name)
        => Assert.Throws<ArgumentException>(() => ApplicationPages.Key(scope, name));
}
