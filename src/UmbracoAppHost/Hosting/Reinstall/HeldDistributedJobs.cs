using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Infrastructure.BackgroundJobs;
using Umbraco.Cms.Infrastructure.Notifications;
using Umbraco.Cms.Infrastructure.Services;

namespace UmbracoAppHost.Hosting;

/// <summary>Opens when this start has finished installing or upgrading the site and the applications have started.</summary>
internal sealed class StartupGate(IHostApplicationLifetime lifetime)
{
    private readonly TaskCompletionSource installed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal void Installed() => installed.TrySetResult();
    internal void Started() => started.TrySetResult();

    internal async Task WaitAsync()
    {
        var stopping = lifetime.ApplicationStopping;
        await installed.Task.WaitAsync(stopping);
        // An application that fails as it starts keeps the ones after it from starting. It does not keep the site's scheduled publishing.
        await Task.WhenAny(started.Task, Task.Delay(TimeSpan.FromMinutes(30), stopping));
        stopping.ThrowIfCancellationRequested();
    }
}

/// <summary>
/// Umbraco registers its distributed background jobs a minute after the start, whether or not the first import is still writing. SQLite
/// then refuses the import's next write ("database is locked"), and Umbraco retries it for ten minutes before the start fails.
/// </summary>
internal sealed class HeldDistributedJobs(IDistributedJobService jobs, StartupGate gate) : IDistributedJobService
{
    public async Task EnsureJobsAsync()
    {
        await gate.WaitAsync();
        await jobs.EnsureJobsAsync();
    }

    public Task<IDistributedBackgroundJob?> TryTakeRunnableAsync() => jobs.TryTakeRunnableAsync();
    public Task FinishAsync(string jobName) => jobs.FinishAsync(jobName);
}

/// <summary>
/// Umbraco runs its recurring jobs as soon as the runtime level is Run, which is before the first import. Its server registration writes
/// 15 seconds after the start. A write between an import's read and its next write stops the import on SQLite for about ten minutes.
/// </summary>
internal sealed class HeldRecurringJobs(StartupGate gate) : INotificationAsyncHandler<RecurringBackgroundJobExecutingNotification>
{
    public Task HandleAsync(RecurringBackgroundJobExecutingNotification notification, CancellationToken ct) => gate.WaitAsync().WaitAsync(ct);
}
