using Discord;
using Discord.WebSocket;
using Microsoft.EntityFrameworkCore;
using OsrsChannelBot.Core;
using OsrsChannelBot.Data;

namespace OsrsChannelBot.Services;

/// <summary>
/// Owner activity and image storage (spec §8, §9 Storage limits). Only the owner's posts reset the
/// idle clock or count toward storage; channels outside the database are never tracked.
/// </summary>
public sealed class ActivityTracker(
    IDbContextFactory<BotDbContext> dbf, DiscordSocketClient client, GuildContext guild,
    ChannelService channels, ILogger<ActivityTracker> log)
{
    private BotOptions O => guild.Options;

    public async Task OnMessageAsync(IMessage m)
    {
        if (m.Author.IsBot || m.Channel is not IGuildChannel) return;
        await using var db = await dbf.CreateDbContextAsync();
        var ac = await db.AccountChannels.FindAsync(m.Channel.Id);
        if (ac is null || ac.State is ChannelState.Deleted || m.Author.Id != ac.OwnerUserId) return;

        var at = m.Timestamp.UtcDateTime;
        if (at > ac.LastOwnerPostUtc) ac.LastOwnerPostUtc = at;
        var warn = await RecordImagesAsync(db, ac, m);
        await db.SaveChangesAsync();

        if (warn is { } threshold) await SendStorageWarningAsync(ac, threshold);
        if (ac.State is ChannelState.Archived or ChannelState.Deleting)
            _ = channels.RestoreAsync(ac.DiscordId, ac.OwnerUserId, "Owner posted");
    }

    public async Task OnMessagesDeletedAsync(ulong channelId, IReadOnlyCollection<ulong> messageIds)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var images = await db.ChannelImages
            .Where(i => i.ChannelId == channelId && messageIds.Contains(i.MessageId)).ToListAsync();
        if (images.Count == 0) return;
        var ac = await db.AccountChannels.FindAsync(channelId);
        if (ac is not null) ac.ImageBytesUsed = Math.Max(0, ac.ImageBytesUsed - images.Sum(i => i.Bytes));
        db.ChannelImages.RemoveRange(images);
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Records the owner's images in a message (idempotent). Returns a storage threshold to warn
    /// about when this message crossed one that hasn't been warned yet.
    /// </summary>
    public async Task<double?> RecordImagesAsync(BotDbContext db, AccountChannel ac, IMessage m)
    {
        foreach (var img in MessageHistory.Images(m))
        {
            bool known = await db.ChannelImages.AnyAsync(i =>
                i.ChannelId == ac.DiscordId && i.MessageId == m.Id && i.AttachmentId == img.AttachmentId);
            if (known) continue;
            db.ChannelImages.Add(new ChannelImage
            {
                ChannelId = ac.DiscordId, MessageId = m.Id, AttachmentId = img.AttachmentId,
                Bytes = img.Bytes, PostedUtc = m.Timestamp.UtcDateTime,
            });
            ac.ImageBytesUsed += img.Bytes;
        }
        var threshold = LifecycleMath.StorageThreshold(ac.ImageBytesUsed, O.LimitFor(ac.StorageLimitBytes), O.StorageWarnAt);
        if (threshold is { } t && t > (ac.StorageWarnedAt ?? 0))
        {
            ac.StorageWarnedAt = t;
            return t;
        }
        return null;
    }

    private async Task SendStorageWarningAsync(AccountChannel ac, double threshold)
    {
        long limit = O.LimitFor(ac.StorageLimitBytes);
        var usage = $"{Fmt.Bytes(ac.ImageBytesUsed)} of {Fmt.Bytes(limit)} ({(double)ac.ImageBytesUsed / limit:P0})";
        var text = threshold >= 1.0
            ? $"<@{ac.OwnerUserId}> this channel has reached its image storage limit: {usage}. Further images still post normally but won't be saved in the transcript. You can ask for more with `/storage increase`."
            : $"<@{ac.OwnerUserId}> this channel has used {usage} of its image storage. You can ask moderators for more with `/storage increase`.";
        try { await guild.PostAsync(ac.DiscordId, text); }
        catch (Exception e) { log.LogWarning(e, "Couldn't post storage warning in {Channel}", ac.DiscordId); }
    }

    /// <summary>
    /// After a restart: picks up owner posts sent while the bot was down (spec §8 catch-up), then
    /// recounts stored images from full history so deletions during downtime are subtracted.
    /// </summary>
    public async Task CatchUpAsync(CancellationToken ct)
    {
        List<AccountChannel> list;
        await using (var db = await dbf.CreateDbContextAsync(ct))
            list = await db.AccountChannels.AsNoTracking().Where(c => c.State != ChannelState.Deleted).ToListAsync(ct);

        foreach (var ac in list)
        {
            try { await CatchUpChannelAsync(ac.DiscordId, ct); }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { log.LogWarning(e, "Catch-up failed for {Channel}", ac.DiscordId); }
        }
        log.LogInformation("Activity catch-up finished for {Count} channels", list.Count);

        foreach (var ac in list)
        {
            try { await RecountImagesAsync(ac.DiscordId, ct); }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { log.LogWarning(e, "Image recount failed for {Channel}", ac.DiscordId); }
        }
        log.LogInformation("Image recount finished");
    }

    private async Task CatchUpChannelAsync(ulong channelId, CancellationToken ct)
    {
        if (await client.Rest.GetChannelAsync(channelId) is not IMessageChannel ch) return;
        await using var db = await dbf.CreateDbContextAsync(ct);
        var ac = await db.AccountChannels.FindAsync([channelId], ct);
        if (ac is null) return;
        var start = ac.LastOwnerPostUtc;
        double? warn = null;
        await foreach (var m in MessageHistory.ReadAfterAsync(ch, SnowflakeUtils.ToSnowflake(start), ct))
        {
            if (m.Author.Id != ac.OwnerUserId) continue;
            if (m.Timestamp.UtcDateTime > ac.LastOwnerPostUtc) ac.LastOwnerPostUtc = m.Timestamp.UtcDateTime;
            warn = await RecordImagesAsync(db, ac, m) ?? warn;
        }
        await db.SaveChangesAsync(ct);
        if (warn is { } t) await SendStorageWarningAsync(ac, t);
        if (ac.LastOwnerPostUtc > start && ac.State is ChannelState.Archived or ChannelState.Deleting)
            _ = channels.RestoreAsync(ac.DiscordId, ac.OwnerUserId, "Owner posted while the bot was offline");
    }

    /// <summary>Rebuilds a channel's ChannelImage rows from its full history.</summary>
    public async Task RecountImagesAsync(ulong channelId, CancellationToken ct)
    {
        if (await client.Rest.GetChannelAsync(channelId) is not IMessageChannel ch) return;
        await using var db = await dbf.CreateDbContextAsync(ct);
        var ac = await db.AccountChannels.FindAsync([channelId], ct);
        if (ac is null) return;

        var seen = new HashSet<(ulong, ulong)>();
        var fresh = new List<ChannelImage>();
        await foreach (var m in MessageHistory.ReadAfterAsync(ch, 0, ct))
        {
            if (m.Author.Id != ac.OwnerUserId) continue;
            foreach (var img in MessageHistory.Images(m))
            {
                seen.Add((m.Id, img.AttachmentId));
                fresh.Add(new ChannelImage
                {
                    ChannelId = channelId, MessageId = m.Id, AttachmentId = img.AttachmentId,
                    Bytes = img.Bytes, PostedUtc = m.Timestamp.UtcDateTime,
                });
            }
        }
        var existing = await db.ChannelImages.Where(i => i.ChannelId == channelId).ToListAsync(ct);
        var have = existing.Select(i => (i.MessageId, i.AttachmentId)).ToHashSet();
        db.ChannelImages.RemoveRange(existing.Where(i => !seen.Contains((i.MessageId, i.AttachmentId))));
        db.ChannelImages.AddRange(fresh.Where(f => !have.Contains((f.MessageId, f.AttachmentId))));
        ac.ImageBytesUsed = fresh.Sum(f => f.Bytes);
        await db.SaveChangesAsync(ct);
    }
}

public static class Fmt
{
    public static string Bytes(long b) => b switch
    {
        >= 1L << 30 => $"{b / (double)(1L << 30):0.##} GB",
        >= 1L << 20 => $"{b / (double)(1L << 20):0.#} MB",
        >= 1L << 10 => $"{b / 1024.0:0} KB",
        _ => $"{b} B",
    };

    /// <summary>Discord timestamp that shows in each viewer's local time.</summary>
    public static string When(DateTime utc) => $"<t:{new DateTimeOffset(utc, TimeSpan.Zero).ToUnixTimeSeconds()}:F>";
}
