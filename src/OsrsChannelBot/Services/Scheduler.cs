using System.Globalization;

namespace OsrsChannelBot.Services;

/// <summary>Runs the hourly and daily jobs once the bot is connected.</summary>
public sealed class Scheduler(
    BotReady ready, TranscriptRequests transcripts, LifecycleService lifecycle, LookalikeService lookalikes,
    StorageRequests storage, CostService cost, StructuralQueue queue, Settings settings, GuildContext guild,
    ILogger<Scheduler> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await ready.WaitAsync(ct);
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(10));
        var lastHourly = DateTime.MinValue;
        do
        {
            var now = DateTime.UtcNow;
            if (now - lastHourly >= TimeSpan.FromHours(1))
            {
                lastHourly = now;
                await Safe("hourly: auto-approve", () => transcripts.AutoApproveAsync());
                await Safe("hourly: rehydrations", () => transcripts.CheckRehydrationsAsync(ct));
            }
            if (await DailyDueAsync(now))
            {
                await settings.SetAsync(Settings.LastDailyRunKey, now.ToString("O", CultureInfo.InvariantCulture));
                log.LogInformation("Running daily job");
                queue.MarkDirty();
                await Safe("daily: lifecycle", () => lifecycle.RunAsync(ct));
                await Safe("daily: lookalikes", lookalikes.ScanAsync);
                await Safe("daily: storage requests", storage.RepostStaleAsync);
                await Safe("daily: cost", () => cost.SnapshotAsync(ct));
            }
        } while (await timer.WaitForNextTickAsync(ct));
    }

    /// <summary>Due once the configured time of day has passed and the last run was before it.</summary>
    private async Task<bool> DailyDueAsync(DateTime now)
    {
        var slot = now.Date + guild.Options.DailyRunAtUtc;
        if (now < slot) slot = slot.AddDays(-1);
        var last = await settings.GetAsync(Settings.LastDailyRunKey);
        return last == null || DateTime.Parse(last, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind) < slot;
    }

    private async Task Safe(string name, Func<Task> job)
    {
        try { await job(); }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) { log.LogError(e, "Job {Job} failed", name); }
    }
}

/// <summary>Completes once the gateway is ready and startup sync has run.</summary>
public sealed class BotReady
{
    private readonly TaskCompletionSource _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public void Set() => _tcs.TrySetResult();
    public Task WaitAsync(CancellationToken ct) => _tcs.Task.WaitAsync(ct);
}
