using System.Globalization;
using Microsoft.EntityFrameworkCore;
using OsrsChannelBot.Data;

namespace OsrsChannelBot.Services;

/// <summary>Bot-side storage cost estimate and spike alerts (spec §9 Cost alerts).</summary>
public sealed class CostService(
    IDbContextFactory<BotDbContext> dbf, TranscriptStore store, Settings settings, GuildContext guild, Audit audit)
{
    private const decimal Gb = 1024m * 1024m * 1024m;
    private BotOptions O => guild.Options;

    public async Task RecordUploadAsync(ulong channelId, long bytes)
    {
        if (bytes > O.SpikeTranscriptBytes)
            await audit.AlertAsync($"Transcript for <#{channelId}> ({channelId}) is {Fmt.Bytes(bytes)}, over the {Fmt.Bytes(O.SpikeTranscriptBytes)} spike threshold.");

        await using var db = await dbf.CreateDbContextAsync();
        var snap = await TodayAsync(db);
        long before = snap.UploadedBytes;
        snap.UploadedBytes += bytes;
        await db.SaveChangesAsync();
        if (before <= O.SpikeDailyUploadBytes && snap.UploadedBytes > O.SpikeDailyUploadBytes)
            await audit.AlertAsync($"More than {Fmt.Bytes(O.SpikeDailyUploadBytes)} of transcripts were uploaded today ({Fmt.Bytes(snap.UploadedBytes)}).");
    }

    public async Task RecordReadAsync(long bytes)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var snap = await TodayAsync(db);
        snap.ReadBytes += bytes;
        await db.SaveChangesAsync();
    }

    /// <summary>Daily: sums what's held per tier plus this month's reads and estimates the month's cost.</summary>
    public async Task<decimal> SnapshotAsync(CancellationToken ct)
    {
        if (!store.Enabled) return 0;
        var (cold, archive, other) = await store.UsageAsync(ct);
        await using var db = await dbf.CreateDbContextAsync(ct);
        var today = await TodayAsync(db);
        var monthStart = new DateTime(today.DayUtc.Year, today.DayUtc.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        long reads = await db.CostSnapshots.Where(s => s.DayUtc >= monthStart).SumAsync(s => s.ReadBytes, ct);

        var estimate = cold / Gb * O.PriceColdPerGbMonth
                       + archive / Gb * O.PriceArchivePerGbMonth
                       + other / Gb * O.PriceHotPerGbMonth
                       + reads / Gb * O.PriceColdReadPerGb;
        today.ColdBytes = cold;
        today.ArchiveBytes = archive;
        today.EstimatedMonthUsd = decimal.Round(estimate, 4);
        await db.SaveChangesAsync(ct);

        // Alert past CostAlertUsd, then each time the estimate doubles; resets each month.
        var month = monthStart.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        decimal level = 0;
        if (await settings.GetAsync(Settings.CostAlertMonthKey) == month
            && decimal.TryParse(await settings.GetAsync(Settings.CostAlertLevelKey), CultureInfo.InvariantCulture, out var l))
            level = l;
        decimal next = level == 0 ? O.CostAlertUsd : level * 2;
        if (estimate >= next)
        {
            await settings.SetAsync(Settings.CostAlertMonthKey, month);
            await settings.SetAsync(Settings.CostAlertLevelKey, next.ToString(CultureInfo.InvariantCulture));
            await audit.AlertAsync($"Estimated transcript storage cost this month is **${estimate:0.00}** (alert level ${next:0.00}; Azure budget ${O.MonthlyBudgetUsd:0.00}).");
        }
        return estimate;
    }

    public async Task<CostSnapshot?> LatestAsync()
    {
        await using var db = await dbf.CreateDbContextAsync();
        return await db.CostSnapshots.AsNoTracking().OrderByDescending(s => s.DayUtc).FirstOrDefaultAsync();
    }

    private static async Task<CostSnapshot> TodayAsync(BotDbContext db)
    {
        var day = DateTime.UtcNow.Date;
        var snap = await db.CostSnapshots.FindAsync(day);
        if (snap is null)
        {
            snap = new CostSnapshot { DayUtc = DateTime.SpecifyKind(day, DateTimeKind.Utc) };
            db.CostSnapshots.Add(snap);
        }
        return snap;
    }
}
