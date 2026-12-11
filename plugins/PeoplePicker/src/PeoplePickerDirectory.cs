using System.DirectoryServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using IdentityServer.Directory;

namespace UmbracoAppHost.PeoplePicker;

/// <summary>Queries both search and SID selection under the published picker's root and filters.</summary>
public interface IPeoplePickerDirectory
{
    Task<IReadOnlyList<DirectoryUser>> SearchAsync(PeoplePickerSettings settings, IReadOnlyList<string> terms, CancellationToken ct);
    Task<DirectoryUser?> FindAsync(PeoplePickerSettings settings, string sid, CancellationToken ct);
}

// LDAP can match any value of a search attribute. Keep the extra values for search because
// the shared DirectoryUser contract exposes the first value for scalar form mappings.
internal sealed record PeoplePickerDirectoryUser : DirectoryUser
{
    internal required string[] AdditionalSearchValues { get; init; }
}

public sealed class PeoplePickerDirectory : IPeoplePickerDirectory
{
    private readonly ILogger<PeoplePickerDirectory> logger;
    private readonly TimeProvider? clock;
    private readonly Func<PeoplePickerSettings, string, int, CancellationToken, IReadOnlyList<DirectoryUser>> runQuery;
    private readonly SemaphoreSlim gate;
    private readonly TimeSpan? executionTimeoutOverride;

    public PeoplePickerDirectory(ILogger<PeoplePickerDirectory> logger, TimeProvider? clock = null)
    {
        this.logger = logger;
        this.clock = clock;
        runQuery = Query;
        gate = new SemaphoreSlim(MaxConcurrentQueries, MaxConcurrentQueries);
    }

    internal PeoplePickerDirectory(
        ILogger<PeoplePickerDirectory> logger,
        Func<PeoplePickerSettings, string, int, CancellationToken, IReadOnlyList<DirectoryUser>> query,
        int maxConcurrency = MaxConcurrentQueries,
        TimeSpan? executionTimeoutOverride = null)
    {
        this.logger = logger;
        runQuery = query;
        gate = new SemaphoreSlim(maxConcurrency, maxConcurrency);
        this.executionTimeoutOverride = executionTimeoutOverride;
    }

    /// <summary>
    /// Entries asked for per page. Excluded accounts are dropped here, after the directory answers, so one page may hold
    /// none of the people wanted. 200 keeps a page well under Active Directory's MaxPageSize (1000) and a search that
    /// fills its results early from fetching many entries it never reads.
    /// </summary>
    internal const int PageSize = 200;

    /// <summary>
    /// Candidates one search reads at most, ten pages: room for hundreds of excluded service or administrative accounts
    /// ahead of the people, while a term that matches most of the directory stops instead of walking all of it.
    /// </summary>
    internal const int MaxCandidates = 2000;

    /// <summary>
    /// Maximum concurrent synchronous Win32 ADSI directory queries allowed across the process so slow or unreachable
    /// Domain Controllers cannot exhaust the ASP.NET Core thread pool.
    /// </summary>
    internal const int MaxConcurrentQueries = 16;

    public Task<IReadOnlyList<DirectoryUser>> SearchAsync(PeoplePickerSettings settings, IReadOnlyList<string> terms, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var filter = Filter(settings, terms);
        return ExecuteAsync(settings, token => runQuery(settings, filter, 0, token), ct);
    }

    public async Task<DirectoryUser?> FindAsync(PeoplePickerSettings settings, string sid, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows()) throw new DirectoryUnavailableException("Directory lookup requires Windows and a reachable domain.");
        byte[] bytes;
        try {
            var identity = new SecurityIdentifier(sid);
            bytes = new byte[identity.BinaryLength]; identity.GetBinaryForm(bytes, 0);
        }
        catch (ArgumentException) { throw new DirectoryQueryException("Choose a valid Windows SID."); }
        var assertion = "(objectSid=" + string.Concat(bytes.Select(b => "\\" + b.ToString("x2"))) + ")";
        var filter = Filter(settings, [], assertion);
        return (await ExecuteAsync(settings, token => runQuery(settings, filter, 1, token), ct).ConfigureAwait(false)).SingleOrDefault();
    }

    private async Task<IReadOnlyList<DirectoryUser>> ExecuteAsync(
        PeoplePickerSettings settings,
        Func<CancellationToken, IReadOnlyList<DirectoryUser>> work,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var waitTimeout = TimeSpan.FromSeconds(Math.Clamp(settings.TimeoutSeconds, 1, 15));
        if (!await gate.WaitAsync(waitTimeout, ct).ConfigureAwait(false))
        {
            logger.LogWarning("People picker directory lookup timed out waiting for an available query slot.");
            throw new DirectoryUnavailableException("The directory could not be reached. Try again later.");
        }

        var executionLimit = executionTimeoutOverride ?? TimeSpan.FromSeconds(Math.Clamp(settings.TimeoutSeconds, 1, 15) * 2 + 2);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linkedCts.CancelAfter(executionLimit);
        var workerToken = linkedCts.Token;

        Task<IReadOnlyList<DirectoryUser>> task;
        try
        {
            task = Task.Run(() =>
            {
                try
                {
                    workerToken.ThrowIfCancellationRequested();
                    return work(workerToken);
                }
                finally
                {
                    gate.Release();
                }
            }, CancellationToken.None);
        }
        catch
        {
            gate.Release();
            throw;
        }

        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        try
        {
            return await task.WaitAsync(executionLimit, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            logger.LogWarning("People picker directory lookup exceeded execution timeout ({TimeoutSeconds}s).", settings.TimeoutSeconds);
            throw new DirectoryUnavailableException("The directory could not be reached. Try again later.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("People picker directory lookup exceeded execution timeout ({TimeoutSeconds}s).", settings.TimeoutSeconds);
            throw new DirectoryUnavailableException("The directory could not be reached. Try again later.");
        }
    }

    internal static string Filter(PeoplePickerSettings settings, IReadOnlyList<string> terms, string? identity = null)
    {
        settings.Validate();
        if (identity is null) DirectoryQuery.EnsureGlobalTerms(terms, settings.MinTermLength);
        static string Escape(string text) => text.Replace("\\", "\\5c").Replace("*", "\\2a").Replace("(", "\\28").Replace(")", "\\29").Replace("\0", "\\00");
        return "(&(objectCategory=person)(objectClass=user)"
            + (settings.EnabledOnly ? "(!(userAccountControl:1.2.840.113556.1.4.803:=2))" : "")
            + settings.AdditionalFilter + identity
            + string.Concat(terms.Select(term => "(|" + string.Concat(settings.SearchAttributes.Select(attribute => "(" + attribute + "=*" + Escape(term) + "*)")) + ")")) + ")";
    }

    /// <summary>
    /// The eligible people among <paramref name="candidates"/>, in the directory's order. Reading stops at
    /// <see cref="PeoplePickerSettings.MaxResults"/> people, at the end of the candidates, after <see cref="MaxCandidates"/>
    /// candidates (a null one, an entry that is no person, counts too) or once the picker's timeout has passed since the
    /// search began; whoever was found by then is the answer. The directory's own time limits apply to each page, so a
    /// page already being fetched at the deadline can add up to one more timeout.
    /// </summary>
    internal static IReadOnlyList<DirectoryUser> Collect(IEnumerable<DirectoryUser?> candidates, PeoplePickerSettings settings,
        TimeProvider clock, CancellationToken ct)
    {
        var deadline = clock.GetUtcNow() + TimeSpan.FromSeconds(settings.TimeoutSeconds);
        var people = new List<DirectoryUser>();
        var examined = 0;
        foreach (var person in candidates) {
            ct.ThrowIfCancellationRequested();
            if (person is not null && settings.Includes(person) && people.Count < settings.MaxResults) people.Add(person);
            if (people.Count == settings.MaxResults || ++examined == MaxCandidates || clock.GetUtcNow() >= deadline) break;
        }
        return people;
    }

    /// <summary>
    /// Runs <paramref name="filter"/>: a lookup of at most <paramref name="sizeLimit"/> entries, or with 0 a search read in
    /// pages of <see cref="PageSize"/> until <see cref="Collect"/> stops it.
    /// </summary>
    private IReadOnlyList<DirectoryUser> Query(PeoplePickerSettings settings, string filter, int sizeLimit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows()) throw new DirectoryUnavailableException("Directory lookup requires Windows and a reachable domain.");
        try {
            var time = clock ?? TimeProvider.System;
            var distinguishedName = settings.DistinguishedName;
            if (distinguishedName.Length == 0) {
                using var domain = new DirectoryEntry("LDAP://RootDSE");
                distinguishedName = domain.Properties["defaultNamingContext"].Value as string
                    ?? throw new DirectoryUnavailableException("The default directory domain is unavailable.");
            }
            var timeout = TimeSpan.FromSeconds(settings.TimeoutSeconds);
            using var root = new DirectoryEntry("LDAP://" + distinguishedName);
            using var search = new DirectorySearcher(root) {
                Filter = filter, SearchScope = settings.IncludeChildOus ? SearchScope.Subtree : SearchScope.OneLevel,
                SizeLimit = sizeLimit, PageSize = sizeLimit == 0 ? PageSize : 0, ClientTimeout = timeout,
                ServerTimeLimit = timeout, ServerPageTimeLimit = timeout, ReferralChasing = ReferralChasingOption.None,
            };
            search.PropertiesToLoad.AddRange(settings.Properties);
            // Leaving the enumeration early disposes the results, which abandons the rest of a paged search.
            using var found = search.FindAll();
            [SupportedOSPlatform("windows")]
            DirectoryUser? ReadPerson(SearchResult entry) => Person(settings, name =>
                entry.Properties.Contains(name) ? entry.Properties[name].Cast<object>() : []);
            return Collect(found.Cast<SearchResult>().Select(ReadPerson), settings, time, ct);
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or UnauthorizedAccessException) {
            // Do not log search terms, SIDs or returned personal information.
            logger.LogWarning("People picker directory lookup failed ({ErrorType}).", error.GetType().Name);
            throw new DirectoryUnavailableException("The directory could not be reached. Try again later.");
        }
    }

    /// <summary>The person a search result describes, or null for an entry without a SID.</summary>
    internal static DirectoryUser? Person(PeoplePickerSettings settings, Func<string, IEnumerable<object>> values)
    {
        if (!OperatingSystem.IsWindows()) return null; // Query refused other platforms before any result could exist.
        object? Value(string name) => values(name).FirstOrDefault();
        string? Text(string name) => Value(name) is string text && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;
        if (Value("objectSid") is not byte[] sid) return null;
        var username = Text("sAMAccountName") ?? "";
        return new PeoplePickerDirectoryUser {
            Sid = new SecurityIdentifier(sid, 0).Value, Guid = Value("objectGUID") is byte[] guid ? new Guid(guid).ToString() : "",
            AccountName = username, UserName = username, DisplayName = Text("displayName") ?? username,
            GivenName = Text("givenName"), Surname = Text("sn"), Email = Text("mail"), Telephone = Text("telephoneNumber"),
            Enabled = (Convert.ToInt32(Value("userAccountControl") ?? 0) & 2) == 0,
            Attributes = settings.SearchAttributes.Concat(settings.ReturnedAttributes).Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(name => Text(name) is not null).ToDictionary(name => name, name => Text(name)!, StringComparer.OrdinalIgnoreCase),
            AdditionalSearchValues = settings.SearchAttributes.SelectMany(name => values(name).Skip(1)).OfType<string>().ToArray(),
        };
    }
}
