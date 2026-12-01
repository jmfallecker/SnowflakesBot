using System.Threading.Channels;

namespace OsrsChannelBot.Services;

/// <summary>
/// The single queue every structural Discord change goes through (spec §1, §6). Runs one job at a
/// time. Reconcile requests are coalesced: marking restrictions dirty schedules at most one pending
/// reconcile job, which handles everything marked before it starts.
/// </summary>
public sealed class StructuralQueue(IServiceProvider services, ILogger<StructuralQueue> log) : BackgroundService
{
    private readonly Channel<(string Name, Func<CancellationToken, Task> Job)> _jobs =
        Channel.CreateUnbounded<(string, Func<CancellationToken, Task>)>(new UnboundedChannelOptions { SingleReader = true });

    private readonly object _dirtyLock = new();
    private bool _reconcileQueued;
    private readonly HashSet<int> _dirty = [];

    public Task<T> EnqueueAsync<T>(string name, Func<CancellationToken, Task<T>> job)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _jobs.Writer.TryWrite((name, async ct =>
        {
            try { tcs.SetResult(await job(ct)); }
            catch (Exception e) { tcs.SetException(e); }
        }));
        return tcs.Task;
    }

    public Task EnqueueAsync(string name, Func<CancellationToken, Task> job) =>
        EnqueueAsync<bool>(name, async ct => { await job(ct); return true; });

    /// <summary>Marks restrictions as needing a re-layout and schedules a reconcile.</summary>
    public void MarkDirty(params int[] restrictionIds)
    {
        lock (_dirtyLock)
        {
            _dirty.UnionWith(restrictionIds);
            if (_reconcileQueued) return;
            _reconcileQueued = true;
        }
        _ = EnqueueAsync("reconcile", async ct =>
        {
            int[] ids;
            lock (_dirtyLock)
            {
                ids = [.. _dirty];
                _dirty.Clear();
                _reconcileQueued = false;
            }
            await services.GetRequiredService<Reconciler>().RunAsync(ids, ct);
        });
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var (name, job) in _jobs.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                log.LogDebug("Running queue job {Job}", name);
                await job(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                log.LogError(e, "Queue job {Job} failed", name);
            }
        }
    }
}
