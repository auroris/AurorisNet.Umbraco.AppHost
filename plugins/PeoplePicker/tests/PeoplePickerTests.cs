using System.Security.Claims;
using System.Text.Json;
using AurorisNet.AppBlocks.AccountPickers;
using AurorisNet.AppBlocks.DataSources;
using AurorisNet.AppBlocks.Forms;
using IdentityServer.Directory;
using Microsoft.Extensions.Logging.Abstractions;
using UmbracoAppHost.PeoplePicker;

namespace UmbracoAppHost.Tests;

public sealed class PeoplePickerTests
{
    private static PeoplePickerSettings Settings => new() { EntireDomain = true, IdentityField = "personSid", NameField = "personName" };
    private static DirectoryUser Person => new() {
        Sid = "S-1-5-21-1-2-3-1001", Guid = Guid.NewGuid().ToString(), AccountName = "TEST\\person", UserName = "person",
        DisplayName = "Example Person", GivenName = "Example", Enabled = true,
    };
    private static PeoplePickerDefinition Picker(PeoplePickerSettings? settings = null) => new(Guid.NewGuid(), Guid.NewGuid(), settings ?? Settings);

    [Theory]
    [InlineData("", "0", "OU=Default,DC=example,DC=test")]
    [InlineData("", "1", "")]
    [InlineData("OU=Authored,DC=example,DC=test", "0", "OU=Authored,DC=example,DC=test")]
    public void Only_an_empty_local_search_uses_the_configured_user_root(string searchRoot, string entireDomain, string expected)
    {
        var settings = PeoplePickerSettings.Read(key => key switch {
            "identityField" => "sid", "nameField" => "name", "searchRoot" => searchRoot,
            "entireDomain" => entireDomain, _ => "",
        }, " OU=Default,DC=example,DC=test ");
        Assert.Equal(expected, settings.SearchRoot);
    }

    [Fact]
    public void Published_false_values_survive_reading_and_fingerprinting()
    {
        var values = new Dictionary<string, string> {
            ["entireDomain"] = "1", ["identityField"] = "sid", ["nameField"] = "name",
            ["includeChildOus"] = "0", ["enabledOnly"] = "False", ["allowManualEntry"] = "false",
        };
        var settings = PeoplePickerSettings.Read(key => values.GetValueOrDefault(key) ?? "");
        Assert.False(settings.IncludeChildOus); Assert.False(settings.EnabledOnly); Assert.False(settings.AllowManualEntry);
        Assert.Equal(settings.Fingerprint, settings.Fingerprint);
        Assert.NotEqual(settings.Fingerprint, (settings with { EnabledOnly = true }).Fingerprint);
        Assert.DoesNotContain("Fingerprint", JsonSerializer.Serialize(settings));
    }

    [Theory]
    [InlineData("searchRoot", "https://other.example/people")]
    [InlineData("searchAttributes", "displayName)(objectClass=*)")]
    [InlineData("maxResults", "50000")]
    [InlineData("timeoutSeconds", "0")]
    [InlineData("cacheMinutes", "1441")]
    [InlineData("additionalFilter", "(givenName=*)(mail=*)")]
    [InlineData("prefillMappings", "unreturnedAttribute=email")]
    [InlineData("prefillMappings", "mail=sid")]
    public void Invalid_published_configuration_is_refused(string key, string value)
    {
        var values = new Dictionary<string, string> { ["entireDomain"] = "1", ["identityField"] = "sid", ["nameField"] = "name", [key] = value };
        Assert.Throws<DirectoryQueryException>(() => PeoplePickerSettings.Read(name => values.GetValueOrDefault(name) ?? ""));
    }

    [Fact]
    public void Use_my_details_is_read_from_the_block_and_selects_the_visitors_own_SID()
    {
        string Value(string key) => key switch {
            "entireDomain" or "useMyDetails" => "1", "identityField" => "personSid", "nameField" => "personName", _ => "" };
        var settings = PeoplePickerSettings.Read(Value);
        Assert.True(settings.UseMyDetails);
        Assert.False(PeoplePickerSettings.Read(key => key == "useMyDetails" ? "" : Value(key)).UseMyDetails);
        var member = new DataSourceUser("member-key", "S-1-5-21-1-2-3-1001", "Example Person", null, [], false);
        Assert.Equal("S-1-5-21-1-2-3-1001", settings.OwnKey(member));
        Assert.Null(settings.OwnKey(member with { Sid = null }));
    }

    [Fact]
    public void Ldap_terms_are_escaped_and_enabled_and_editor_filters_both_apply()
    {
        var filter = PeoplePickerDirectory.Filter(Settings with { AdditionalFilter = "(givenName=*)" }, ["A*)(mail=*)"]);
        Assert.Contains("(displayName=*A\\2a\\29\\28mail=\\2a\\29*)", filter);
        Assert.Contains("(!(userAccountControl:1.2.840.113556.1.4.803:=2))", filter);
        Assert.Contains("(givenName=*)", filter);
    }

    [Fact]
    public void Optional_groups_accept_members_and_users_independently_without_a_sid()
    {
        var member = new DataSourceUser("member", null, "Member", null, ["Requesters"], false);
        var admin = new DataSourceUser("backoffice:1", null, "Admin", null, ["Administrators"], true) { UserGroupAliases = ["admin"] };
        var settings = Settings with { AllowedMemberGroups = ["Requesters"], AllowedUserGroups = ["admin"] };
        Assert.True(PeoplePickerService.Permits(settings, member)); Assert.True(PeoplePickerService.Permits(settings, admin));
        Assert.False(PeoplePickerService.Permits(settings, DataSourceUser.Anonymous));
        Assert.False(PeoplePickerService.Permits(Settings, DataSourceUser.Anonymous));
        Assert.True(PeoplePickerService.Permits(Settings with { AllowAnonymous = true }, DataSourceUser.Anonymous));
        Assert.False(PeoplePickerService.Permits(settings with { AllowAnonymous = true }, DataSourceUser.Anonymous));
        Assert.True(PeoplePickerService.Permits(Settings, member));
        Assert.False(PeoplePickerService.Permits(settings with { AllowedUserGroups = ["Administrators"] }, admin));
    }

    [Fact]
    public void Cache_is_isolated_by_page_block_settings_and_age()
    {
        var clock = new Clock(); using var cache = new PeoplePickerCache(clock);
        var picker = Picker(Settings with { AllowCachedSelection = true, CacheMinutes = 1 });
        cache.Store(picker, Person);
        Assert.Single(cache.Read(picker));
        Assert.Empty(cache.Read(picker with { PageKey = Guid.NewGuid() }));
        Assert.Empty(cache.Read(picker with { BlockKey = Guid.NewGuid() }));
        Assert.Empty(cache.Read(picker with { Settings = picker.Settings with { SearchRoot = "OU=Other,DC=example,DC=com" } }));
        clock.Now += TimeSpan.FromMinutes(2);
        Assert.Empty(cache.Read(picker));
    }

    [Fact]
    public async Task A_live_rejection_removes_cached_eligibility_before_an_outage()
    {
        var clock = new Clock(); using var cache = new PeoplePickerCache(clock);
        var directory = new FakeDirectory { Person = Person };
        var service = new PeoplePickerService(directory, cache, new Users(), []);
        var picker = Picker(Settings with { AllowCachedSelection = true });
        Assert.NotNull(await service.SelectAsync(picker, directory.Person.Sid, TestContext.Current.CancellationToken));
        directory.Offline = true;
        Assert.True((await service.SelectAsync(picker, directory.Person.Sid, TestContext.Current.CancellationToken))!.Cached);
        directory.Offline = false;
        directory.Person = directory.Person with { Enabled = false };
        Assert.Null(await service.SelectAsync(picker, directory.Person.Sid, TestContext.Current.CancellationToken));
        directory.Offline = true;
        await Assert.ThrowsAsync<DirectoryUnavailableException>(() => service.SelectAsync(picker, directory.Person.Sid, TestContext.Current.CancellationToken));
    }

    public static bool SupportsActiveDirectory => OperatingSystem.IsWindows();

    [Fact(Skip = "The AD provider uses Windows security identifiers.", SkipUnless = nameof(SupportsActiveDirectory))]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task A_secondary_directory_attribute_matches_live_and_cached_searches_and_returns_its_first_value()
    {
        var settings = Settings with {
            SearchAttributes = ["displayName", "proxyAddresses"], ReturnedAttributes = ["proxyAddresses", "info"],
            AllowCachedSelection = true,
        };
        var sid = new System.Security.Principal.SecurityIdentifier(Person.Sid);
        var binarySid = new byte[sid.BinaryLength];
        sid.GetBinaryForm(binarySid, 0);
        var properties = new Dictionary<string, object[]>(StringComparer.OrdinalIgnoreCase) {
            ["objectSid"] = [binarySid], ["displayName"] = ["Example Person"],
            ["proxyAddresses"] = ["primary@example.test", "ALTERNATE@example.test"],
            ["info"] = ["first note", "private note"],
        };
        var person = PeoplePickerDirectory.Person(settings, name => properties.GetValueOrDefault(name) ?? []);
        Assert.NotNull(person);
        var directory = new FakeDirectory { Person = person };
        using var cache = new PeoplePickerCache(new Clock());
        IAccountPickerProvider service = new PeoplePickerService(directory, cache, new Users(), []);
        var picker = settings.Scope(Guid.NewGuid(), Guid.NewGuid());
        var ct = TestContext.Current.CancellationToken;
        var live = await service.SearchAsync(picker, "Person alternate", ct);
        Assert.False(live.Cached);
        var attributes = Assert.Single(live.Items).Attributes!;
        Assert.Equal("primary@example.test", attributes["proxyAddresses"]);
        Assert.Equal("first note", attributes["info"]);
        Assert.DoesNotContain("displayName", attributes.Keys);
        Assert.Empty((await service.SearchAsync(picker, "private", ct)).Items);
        directory.Offline = true;
        var cached = await service.SearchAsync(picker, "alternate", ct);
        Assert.True(cached.Cached);
        Assert.Equal("primary@example.test", Assert.Single(cached.Items).Attributes!["proxyAddresses"]);
    }

    [Fact]
    public async Task Cache_is_opt_in_and_searches_never_mark_a_form_identity_validated()
    {
        using var cache = new PeoplePickerCache(new Clock()); var directory = new FakeDirectory { Person = Person };
        var service = new PeoplePickerService(directory, cache, new Users(), []); var picker = Picker();
        Assert.Single((await service.SearchAsync(picker, "Example", TestContext.Current.CancellationToken)).People);
        Assert.False(service.WasValidated(picker.BlockKey, picker.Settings.IdentityField, directory.Person.Sid));
        directory.Offline = true;
        await Assert.ThrowsAsync<DirectoryUnavailableException>(() => service.SelectAsync(picker, directory.Person.Sid, TestContext.Current.CancellationToken));
    }

    private static IEnumerable<DirectoryUser?> Candidates(int excluded, int eligible, Action? read = null)
    {
        for (var i = 0; i < excluded + eligible; i++)
        {
            read?.Invoke();
            yield return Person with { Sid = "S-1-5-21-1-2-3-" + (2000 + i), UserName = i < excluded ? "svc-" + i : "person-" + i };
        }
    }

    [Fact]
    public void A_search_reads_past_excluded_accounts_until_it_has_enough_people()
    {
        var settings = Settings with { ExcludedAccountPattern = "^svc-", MaxResults = 5 };
        var read = 0;
        var people = PeoplePickerDirectory.Collect(Candidates(600, 50, () => read++), settings, new Clock(), TestContext.Current.CancellationToken);
        Assert.Equal(["person-600", "person-601", "person-602", "person-603", "person-604"], people.Select(p => p.UserName));
        Assert.Equal(605, read);
        // Entries without a SID count as candidates but are never people.
        Assert.Equal(2, PeoplePickerDirectory.Collect([null, Person, null, Person with { UserName = "other" }], settings, new Clock(),
            TestContext.Current.CancellationToken).Count);
    }

    [Fact]
    public void A_search_stops_at_the_end_of_the_results_the_candidate_cap_or_the_timeout()
    {
        var settings = Settings with { ExcludedAccountPattern = "^svc-", MaxResults = 5, TimeoutSeconds = 3 };
        Assert.Equal(2, PeoplePickerDirectory.Collect(Candidates(10, 2), settings, new Clock(), TestContext.Current.CancellationToken).Count);

        var read = 0;
        Assert.Empty(PeoplePickerDirectory.Collect(Candidates(PeoplePickerDirectory.MaxCandidates, 5, () => read++), settings, new Clock(), TestContext.Current.CancellationToken));
        Assert.Equal(PeoplePickerDirectory.MaxCandidates, read);

        // The timeout is for the whole search: whoever was found before it passed is the answer.
        var clock = new Clock();
        read = 0;
        var late = PeoplePickerDirectory.Collect(Candidates(0, 50, () => { if (++read > 2) clock.Now += TimeSpan.FromSeconds(2); }), settings, clock,
            TestContext.Current.CancellationToken);
        Assert.Equal(["person-0", "person-1", "person-2", "person-3"], late.Select(p => p.UserName));
    }

    [Fact(Skip = "The AD provider uses Windows security identifiers.", SkipUnless = nameof(SupportsActiveDirectory))]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task Directory_queries_are_offloaded_and_bounded_so_hung_domain_controllers_cannot_starve_request_threads()
    {
        var ct = TestContext.Current.CancellationToken;
        using var unblockWorkers = new ManualResetEventSlim(false);
        var entered = 0;
        var active = 0;
        var maxObserved = 0;
        var twoSlotsReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var directory = new PeoplePickerDirectory(
            NullLogger<PeoplePickerDirectory>.Instance,
            query: (_, _, _, _) =>
            {
                var current = Interlocked.Increment(ref active);
                int snapshot;
                do
                {
                    snapshot = Volatile.Read(ref maxObserved);
                } while (current > snapshot && Interlocked.CompareExchange(ref maxObserved, current, snapshot) != snapshot);

                if (Interlocked.Increment(ref entered) == 2)
                    twoSlotsReady.TrySetResult();

                unblockWorkers.Wait(TimeSpan.FromSeconds(10));
                Interlocked.Decrement(ref active);
                return [Person];
            },
            maxConcurrency: 2,
            executionTimeoutOverride: TimeSpan.FromSeconds(10));

        var fastTimeoutSettings = Settings with { TimeoutSeconds = 1 };

        // Start 2 slow queries occupying all available ADSI worker slots; verify neither blocks the calling async flow synchronously.
        var first = directory.SearchAsync(fastTimeoutSettings, ["Example"], ct);
        var second = directory.FindAsync(fastTimeoutSettings, Person.Sid, ct);
        await twoSlotsReady.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal(2, Volatile.Read(ref active));

        // While all slots remain busy, a cancelled caller aborts immediately with OperationCanceledException...
        using (var cancelWaiter = new CancellationTokenSource(TimeSpan.FromMilliseconds(100)))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => directory.SearchAsync(fastTimeoutSettings, ["Example"], cancelWaiter.Token));
        }

        // ...and an uncancelled caller waiting beyond TimeoutSeconds fails gracefully with DirectoryUnavailableException.
        await Assert.ThrowsAsync<DirectoryUnavailableException>(
            () => directory.SearchAsync(fastTimeoutSettings, ["Example"], ct));

        Assert.Equal(2, Volatile.Read(ref maxObserved));

        // Once the slow workers finish, slots are released and subsequent lookups succeed again.
        unblockWorkers.Set();
        Assert.Single(await first);
        Assert.Equal(Person.Sid, (await second)?.Sid);
        Assert.Single(await directory.SearchAsync(fastTimeoutSettings, ["Example"], ct));
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private sealed class Users : IDataSourceUserResolver
    {
        public Task<DataSourceUser?> ResolveAsync(ClaimsPrincipal principal, CancellationToken ct) => Task.FromResult<DataSourceUser?>(null);
        public Task<DataSourceUser?> ResolveAsync(FormExecutionContext context, CancellationToken ct) => Task.FromResult<DataSourceUser?>(null);
    }
    private sealed class FakeDirectory : IPeoplePickerDirectory
    {
        public required DirectoryUser Person { get; set; }
        public bool Offline;
        public Task<IReadOnlyList<DirectoryUser>> SearchAsync(PeoplePickerSettings settings, IReadOnlyList<string> terms, CancellationToken ct)
            => Offline ? throw new DirectoryUnavailableException("Test outage") : Task.FromResult<IReadOnlyList<DirectoryUser>>([Person]);
        public Task<DirectoryUser?> FindAsync(PeoplePickerSettings settings, string sid, CancellationToken ct)
            => Offline ? throw new DirectoryUnavailableException("Test outage") : Task.FromResult<DirectoryUser?>(Person);
    }
}
