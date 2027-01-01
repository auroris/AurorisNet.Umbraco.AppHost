using Microsoft.Extensions.Hosting;
using Umbraco.Cms.Infrastructure.BackgroundJobs;
using Umbraco.Cms.Infrastructure.Services;
using UmbracoAppHost.Hosting;

namespace UmbracoAppHost.Reinstall.Tests;

public sealed class HeldDistributedJobsTests
{
    private sealed class Lifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource stopping = new();
        public CancellationToken ApplicationStarted => default;
        public CancellationToken ApplicationStopping => stopping.Token;
        public CancellationToken ApplicationStopped => default;
        public void StopApplication() => stopping.Cancel();
        public void Dispose() => stopping.Dispose();
    }

    private sealed class Jobs : IDistributedJobService
    {
        public int Registered { get; private set; }
        public Task EnsureJobsAsync() { Registered++; return Task.CompletedTask; }
        public Task<IDistributedBackgroundJob?> TryTakeRunnableAsync() => Task.FromResult<IDistributedBackgroundJob?>(null);
        public Task FinishAsync(string jobName) => Task.CompletedTask;
    }

    [Fact]
    public async Task Jobs_wait_for_the_installation_and_the_applications()
    {
        using var lifetime = new Lifetime();
        var (jobs, gate) = (new Jobs(), new StartupGate(lifetime));
        var waiting = new HeldDistributedJobs(jobs, gate).EnsureJobsAsync();
        gate.Started();
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal((false, 0), (waiting.IsCompleted, jobs.Registered));
        gate.Installed();
        await waiting.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(1, jobs.Registered);
    }

    [Fact]
    public async Task A_recurring_job_waits_for_the_installation_or_the_stop()
    {
        using var lifetime = new Lifetime();
        using var stopping = new CancellationTokenSource();
        var gate = new StartupGate(lifetime);
        var handler = new HeldRecurringJobs(gate);
        var (waiting, stopped) = (handler.HandleAsync(null!, TestContext.Current.CancellationToken), handler.HandleAsync(null!, stopping.Token));
        gate.Started();
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.False(waiting.IsCompleted);
        await stopping.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stopped.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        gate.Installed();
        await waiting.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_site_that_stops_before_it_has_installed_does_not_wait()
    {
        using var lifetime = new Lifetime();
        var jobs = new Jobs();
        var waiting = new HeldDistributedJobs(jobs, new StartupGate(lifetime)).EnsureJobsAsync();
        lifetime.StopApplication();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.Equal(0, jobs.Registered);
    }
}
