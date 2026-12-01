using System.Globalization;
using Microsoft.EntityFrameworkCore;
using OsrsChannelBot.Core;
using OsrsChannelBot.Data;
using OsrsChannelBot.DiscordApi;

namespace OsrsChannelBot.Services;

public sealed record OpResult(bool Ok, string Message, ulong? ChannelId = null)
{
    public static OpResult Fail(string message) => new(false, message);
}

/// <summary>Structural operations on account channels. Every public method runs through the queue.</summary>
public sealed class ChannelService(
    IDbContextFactory<BotDbContext> dbf, StructuralQueue queue, Reconciler reconciler, DiscordRest rest,
    GuildContext guild, Settings settings, Audit audit, TranscriptStore transcripts, OwnEvents own)
{
    private BotOptions O => guild.Options;

    /// <summary>/request (spec §7). Validation runs inside the queue so concurrent requests can't race.</summary>
    public Task<OpResult> RequestAsync(ulong userId, string account, string restrictionName, bool allowOthers) =>
        queue.EnqueueAsync("request", async ct =>
        {
            await using var db = await dbf.CreateDbContextAsync(ct);
            var restrictions = await db.Restrictions.ToListAsync(ct);
            var r = restrictions.FirstOrDefault(x => string.Equals(x.Name, restrictionName, StringComparison.OrdinalIgnoreCase));
            if (r is null)
                return OpResult.Fail("Unknown restriction. Valid restrictions: " +
                    string.Join(", ", restrictions.Select(x => x.Name).Order(NaturalComparer.Instance)));

            var name = Naming.ChannelName(account);
            if (name.Length == 0) return OpResult.Fail("That account name doesn't make a valid channel name.");

            var live = await db.AccountChannels
                .Where(c => c.State == ChannelState.Active || c.State == ChannelState.Archived).ToListAsync(ct);
            if (live.Any(c => Naming.ChannelName(c.AccountName) == name))
                return OpResult.Fail($"`{account}` already has a channel.");
            if (live.Count(c => c.OwnerUserId == userId) >= O.MaxChannelsPerUser)
                return OpResult.Fail($"You already own {O.MaxChannelsPerUser} channels, which is the limit.");

            var snap = await rest.GetGuildChannelsAsync(ct);
            var managedIds = (await db.RestrictionCategories.Select(c => c.DiscordId).ToListAsync(ct)).ToHashSet();
            if (snap.Any(c => c.ParentId is { } p && managedIds.Contains(p) && c.Name == name))
                return OpResult.Fail($"A channel named `{name}` already exists.");

            var pages = await db.RestrictionCategories
                .Where(c => c.RestrictionId == r.Id && c.Kind == CategoryKind.Active).OrderBy(c => c.Page).ToListAsync(ct);
            pages = pages.Where(p => snap.Any(s => s.Id == p.DiscordId)).ToList();
            var last = pages.LastOrDefault();
            bool needNew = last is null || snap.Count(c => c.ParentId == last.DiscordId) >= O.PageSize;

            if (snap.Count + 1 + (needNew ? 1 : 0) > O.MaxServerChannels)
            {
                await audit.AlertAsync($"A channel request for `{account}` from <@{userId}> was refused: the server is at {snap.Count}/{O.MaxServerChannels} channels.");
                return OpResult.Fail("The server has no room for another channel right now. Moderators have been told.");
            }

            ulong parent = needNew
                ? await reconciler.CreateCategoryAsync(db, snap, r, CategoryKind.Active, (last?.Page ?? 0) + 1, ct)
                : last!.DiscordId;
            if (needNew) snap = await rest.GetGuildChannelsAsync(ct);

            var now = DateTime.UtcNow;
            var ac = new AccountChannel
            {
                OwnerUserId = userId, AccountName = account.Trim(), RestrictionId = r.Id, AllowOthersToPost = allowOthers,
                State = ChannelState.Active, CreatedUtc = now, LastOwnerPostUtc = now,
            };
            var overwrites = reconciler.DesiredOverwrites(ac, Reconciler.ActiveTemplate(db, snap, r.Id), []);
            var created = await rest.CreateChannelAsync(name, ChannelTypes.Text, parent, overwrites, ct);
            ac.DiscordId = created.Id;
            db.AccountChannels.Add(ac);
            await db.SaveChangesAsync(ct);

            await reconciler.RunAsync([r.Id], ct);
            await audit.LogAsync(userId, "Channel requested", created.Id,
                $"`{ac.AccountName}` in {r.Name}, posting {(allowOthers ? "open" : "closed")}");
            await CheckCapacityAsync(snap.Count + 1);
            return new OpResult(true, $"Your channel is ready: <#{created.Id}>", created.Id);
        });

    public Task<OpResult> ArchiveAsync(ulong channelId, ulong actor, string reason) =>
        queue.EnqueueAsync("archive", async ct =>
        {
            await using var db = await dbf.CreateDbContextAsync(ct);
            var ac = await db.AccountChannels.FindAsync([channelId], ct);
            if (ac is null) return OpResult.Fail("That isn't a managed account channel.");
            if (ac.State is not ChannelState.Active) return OpResult.Fail($"That channel is {ac.State}, not Active.");
            ac.State = ChannelState.Archived;
            ac.ArchivedUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            // Hide it first, then move it, so it's never briefly visible in the archive category.
            await reconciler.ApplyChannelPermissionsAsync(db, ac, ct);
            await reconciler.RunAsync([ac.RestrictionId], ct);
            await audit.LogAsync(actor, "Archived", channelId, reason);
            return new OpResult(true, $"Archived <#{channelId}>.");
        });

    public Task<OpResult> RestoreAsync(ulong channelId, ulong actor, string reason) =>
        queue.EnqueueAsync("restore", async ct =>
        {
            await using var db = await dbf.CreateDbContextAsync(ct);
            var ac = await db.AccountChannels.FindAsync([channelId], ct);
            if (ac is null) return OpResult.Fail("That isn't a managed account channel.");
            if (ac.State is not (ChannelState.Archived or ChannelState.Deleting))
                return OpResult.Fail($"That channel is {ac.State}, not Archived.");
            ac.State = ChannelState.Active;
            ac.ArchivedUtc = null;
            if (ac.ExportedUtc is not null)
            {
                await transcripts.DeleteBundleAsync(channelId, ct);
                ac.TranscriptUri = null;
                ac.ExportedUtc = null;
                ac.ExportLastMessageId = null;
            }
            await db.SaveChangesAsync(ct);
            await reconciler.ApplyChannelPermissionsAsync(db, ac, ct);
            await reconciler.RunAsync([ac.RestrictionId], ct);
            await audit.LogAsync(actor, "Restored", channelId, reason);
            return new OpResult(true, $"Restored <#{channelId}>.");
        });

    public Task<OpResult> SetPostingAsync(ulong channelId, bool open, ulong actor) =>
        queue.EnqueueAsync("posting", async ct =>
        {
            await using var db = await dbf.CreateDbContextAsync(ct);
            var ac = await db.AccountChannels.FindAsync([channelId], ct);
            if (ac is null || ac.State is ChannelState.Deleted) return OpResult.Fail("That isn't a managed account channel.");
            ac.AllowOthersToPost = open;
            await db.SaveChangesAsync(ct);
            await reconciler.ApplyChannelPermissionsAsync(db, ac, ct);
            await audit.LogAsync(actor, "Posting changed", channelId, open ? "open" : "closed");
            return new OpResult(true, $"Posting in <#{channelId}> is now **{(open ? "open" : "closed")}**.");
        });

    /// <summary>Deletes the Discord channel. Callers must have verified the transcript first.</summary>
    public Task DeleteVerifiedAsync(ulong channelId, ulong actor, string detail) =>
        queue.EnqueueAsync("delete", async ct =>
        {
            await using var db = await dbf.CreateDbContextAsync(ct);
            var ac = await db.AccountChannels.FindAsync([channelId], ct);
            if (ac is null || ac.State is not ChannelState.Deleting) return;
            own.ExpectDelete(channelId);
            await rest.DeleteChannelAsync(channelId, ct);
            ac.State = ChannelState.Deleted;
            ac.DeletedUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            await reconciler.RunAsync([ac.RestrictionId], ct);
            await audit.LogAsync(actor, "Deleted", channelId, detail);
        });

    /// <summary>Alerts once a day while the server is at or above the capacity threshold (spec §10).</summary>
    public async Task CheckCapacityAsync(int count)
    {
        if (count < O.CapacityAlertThreshold * O.MaxServerChannels) return;
        var today = DateTime.UtcNow.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (await settings.GetAsync(Settings.CapacityAlertDayKey) == today) return;
        await settings.SetAsync(Settings.CapacityAlertDayKey, today);
        await audit.AlertAsync($"The server has {count}/{O.MaxServerChannels} channels (alert threshold {O.CapacityAlertThreshold:P0}).");
    }
}
