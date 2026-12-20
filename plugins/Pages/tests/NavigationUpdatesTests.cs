using AurorisNet.AppBlocks.Publishing;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;
using UmbracoAppHost.Website;

namespace UmbracoAppHost.Pages.Tests;

/// <summary>
/// A page's menu can change without the page: a sibling is published, or put behind Public Access. The date of the last
/// such change moves every page's cache validators. HTTP dates count whole seconds, so the second of the change needs care.
/// </summary>
public sealed class NavigationUpdatesTests
{
    // Later than the moment this process started, which AppBlocks also folds into a page's validators.
    private static readonly DateTimeOffset Change = new(2100, 3, 4, 5, 6, 7, 250, TimeSpan.Zero);
    private static readonly DateTimeOffset SecondOfChange = new(2100, 3, 4, 5, 6, 7, TimeSpan.Zero);

    [Fact]
    public void A_site_whose_menu_never_changed_adds_nothing_to_a_pages_validators()
    {
        var updates = new NavigationUpdates(new Clock { Now = Change });
        var page = Request();
        updates.Register(page);
        Assert.False(page.ApplyCacheHeaders(DateTime.UnixEpoch));
        Assert.True(page.Response.GetTypedHeaders().LastModified < SecondOfChange);
        Assert.Equal("public, max-age=0, must-revalidate", page.Response.Headers.CacheControl.ToString());
    }

    [Fact]
    public void In_the_second_of_a_change_a_page_keeps_the_earlier_date_and_a_revalidation_gets_the_body_uncached()
    {
        var clock = new Clock { Now = Change };
        var updates = new NavigationUpdates(clock);
        updates.Invalidate();

        // The last moment of that second is still too early for the new date.
        foreach (var now in new[] { Change, SecondOfChange.AddTicks(TimeSpan.TicksPerSecond - 1) })
        {
            clock.Now = now;
            var first = Request();
            updates.Register(first);
            Assert.False(first.ApplyCacheHeaders(DateTime.UnixEpoch));
            Assert.Equal(SecondOfChange, first.Response.GetTypedHeaders().LastModified);
            Assert.Equal("public, max-age=0, must-revalidate", first.Response.Headers.CacheControl.ToString());

            // A browser that holds the page under that date may hold the menu from before the change.
            foreach (var header in new[] { HeaderNames.IfModifiedSince, HeaderNames.IfNoneMatch })
            {
                var again = Request();
                again.Request.Headers[header] = first.Response.Headers[header == HeaderNames.IfNoneMatch ? HeaderNames.ETag : HeaderNames.LastModified];
                updates.Register(again);
                Assert.Equal("no-store", again.Response.Headers.CacheControl.ToString());
                Assert.False(again.ApplyCacheHeaders(DateTime.UnixEpoch));
                Assert.Equal(StatusCodes.Status200OK, again.Response.StatusCode);
                Assert.False(again.Response.Headers.ContainsKey(HeaderNames.ETag));
                Assert.False(again.Response.Headers.ContainsKey(HeaderNames.LastModified));
            }
        }
    }

    [Fact]
    public void From_the_next_second_a_page_carries_the_new_date_and_only_a_copy_made_since_is_still_good()
    {
        var clock = new Clock { Now = Change };
        var updates = new NavigationUpdates(clock);
        updates.Invalidate();
        var before = Request();
        updates.Register(before);
        Assert.False(before.ApplyCacheHeaders(DateTime.UnixEpoch));

        var newDate = SecondOfChange.AddSeconds(1);
        foreach (var now in new[] { newDate, newDate.AddHours(3) })
        {
            clock.Now = now;
            var first = Request();
            updates.Register(first);
            Assert.False(first.ApplyCacheHeaders(DateTime.UnixEpoch));
            Assert.Equal(newDate, first.Response.GetTypedHeaders().LastModified);
            Assert.Equal("public, max-age=0, must-revalidate", first.Response.Headers.CacheControl.ToString());

            var stale = Request();
            stale.Request.Headers.IfModifiedSince = before.Response.Headers.LastModified;
            updates.Register(stale);
            Assert.False(stale.ApplyCacheHeaders(DateTime.UnixEpoch));
            Assert.Equal(StatusCodes.Status200OK, stale.Response.StatusCode);
            Assert.Equal("public, max-age=0, must-revalidate", stale.Response.Headers.CacheControl.ToString());

            var current = Request();
            current.Request.Headers.IfNoneMatch = first.Response.Headers.ETag;
            updates.Register(current);
            Assert.True(current.ApplyCacheHeaders(DateTime.UnixEpoch));
            Assert.Equal(StatusCodes.Status304NotModified, current.Response.StatusCode);
        }

        // A change on the stroke of a second waits for the next one as well, and a later change replaces an earlier one.
        clock.Now = newDate.AddHours(4);
        updates.Invalidate();
        var onTheStroke = Request();
        updates.Register(onTheStroke);
        Assert.False(onTheStroke.ApplyCacheHeaders(DateTime.UnixEpoch));
        Assert.Equal(newDate.AddHours(4), onTheStroke.Response.GetTypedHeaders().LastModified);
        clock.Now = newDate.AddHours(4).AddSeconds(1);
        var after = Request();
        updates.Register(after);
        Assert.False(after.ApplyCacheHeaders(DateTime.UnixEpoch));
        Assert.Equal(newDate.AddHours(4).AddSeconds(1), after.Response.GetTypedHeaders().LastModified);
    }

    [Fact]
    public void The_site_gives_it_the_hosts_clock_and_one_made_by_hand_reads_the_systems()
    {
        var clock = new Clock { Now = Change };
        using var withClock = new ServiceCollection().AddSingleton<TimeProvider>(clock).AddSingleton<NavigationUpdates>().BuildServiceProvider();
        var updates = withClock.GetRequiredService<NavigationUpdates>();
        updates.Invalidate();
        clock.Now = Change.AddSeconds(1);
        var page = Request();
        updates.Register(page);
        Assert.False(page.ApplyCacheHeaders(DateTime.UnixEpoch));
        Assert.Equal(SecondOfChange.AddSeconds(1), page.Response.GetTypedHeaders().LastModified);

        // Without a registered clock, and as hosts constructed it before, it reads the system's.
        using var withoutClock = new ServiceCollection().AddSingleton<NavigationUpdates>().BuildServiceProvider();
        foreach (var systemClock in new[] { withoutClock.GetRequiredService<NavigationUpdates>(), new NavigationUpdates() })
        {
            systemClock.Invalidate();
            var today = Request();
            systemClock.Register(today);
            Assert.False(today.ApplyCacheHeaders(DateTime.UnixEpoch));
            Assert.InRange(today.Response.GetTypedHeaders().LastModified!.Value, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1));
        }
        Assert.Throws<ArgumentNullException>(() => new NavigationUpdates(null!));
    }

    private static DefaultHttpContext Request() => new();

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
