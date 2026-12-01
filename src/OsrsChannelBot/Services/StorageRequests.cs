using Discord;
using Microsoft.EntityFrameworkCore;
using OsrsChannelBot.Core;
using OsrsChannelBot.Data;

namespace OsrsChannelBot.Services;

/// <summary>Per-channel image storage limits and increase requests (spec §9 Storage limits).</summary>
public sealed class StorageRequests(IDbContextFactory<BotDbContext> dbf, GuildContext guild, Audit audit)
{
    private BotOptions O => guild.Options;

    public async Task<OpResult> RequestIncreaseAsync(ulong ownerId, string account, string reason)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var ac = await OwnedAsync(db, ownerId, account);
        if (ac is null) return OpResult.Fail("You have no channel by that name.");
        if (await db.StorageIncreaseRequests.AnyAsync(r => r.ChannelId == ac.DiscordId && r.Status == RequestStatus.Pending))
            return OpResult.Fail("A request for this channel is already waiting for moderators.");

        var req = new StorageIncreaseRequest
        {
            ChannelId = ac.DiscordId, RequesterId = ownerId, Reason = reason, RequestedUtc = DateTime.UtcNow,
            Status = RequestStatus.Pending,
        };
        db.StorageIncreaseRequests.Add(req);
        await db.SaveChangesAsync();
        await PostToModsAsync(req, ac, repost: false);
        await audit.LogAsync(ownerId, "Storage increase requested", ac.DiscordId, $"request #{req.Id}: {reason}");
        return new OpResult(true, "Your request was sent to moderators.");
    }

    public async Task<long?> SuggestedLimitAsync(int requestId)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var req = await db.StorageIncreaseRequests.FindAsync(requestId);
        if (req is null) return null;
        var ac = await db.AccountChannels.FindAsync(req.ChannelId);
        return O.LimitFor(ac?.StorageLimitBytes) + O.StorageIncreaseStep;
    }

    public async Task<OpResult> DecideAsync(int requestId, ulong modId, long? newLimit, string? denyReason)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var req = await db.StorageIncreaseRequests.FindAsync(requestId);
        if (req is null) return OpResult.Fail("Unknown request.");
        if (req.Status is not RequestStatus.Pending) return OpResult.Fail($"This request is already {req.Status}.");
        var ac = await db.AccountChannels.FindAsync(req.ChannelId);
        req.DecidedBy = modId;
        req.DecidedUtc = DateTime.UtcNow;
        if (newLimit is { } limit)
        {
            req.Status = RequestStatus.Approved;
            req.NewLimitBytes = limit;
            if (ac is not null) SetLimit(ac, limit);
        }
        else
        {
            req.Status = RequestStatus.Denied;
            req.DenyReason = denyReason;
        }
        await db.SaveChangesAsync();

        if (newLimit is { } l)
        {
            await audit.LogAsync(modId, "Storage limit raised", req.ChannelId, $"request #{req.Id}: {Fmt.Bytes(l)}");
            await guild.DmAsync(req.RequesterId, $"Your storage increase for <#{req.ChannelId}> was approved. The new limit is {Fmt.Bytes(l)}.");
            return new OpResult(true, $"Approved; the limit is now {Fmt.Bytes(l)}.");
        }
        await audit.LogAsync(modId, "Storage increase denied", req.ChannelId, $"request #{req.Id}: {denyReason}");
        await guild.DmAsync(req.RequesterId, $"Your storage increase for <#{req.ChannelId}> was denied. Reason: {denyReason}");
        return new OpResult(true, "Denied; the owner was told why.");
    }

    public async Task<OpResult> SetLimitAsync(ulong channelId, long limit, ulong modId)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var ac = await db.AccountChannels.FindAsync(channelId);
        if (ac is null) return OpResult.Fail("That isn't a managed account channel.");
        SetLimit(ac, limit);
        await db.SaveChangesAsync();
        await audit.LogAsync(modId, "Storage limit set", channelId, Fmt.Bytes(limit));
        return new OpResult(true, $"The limit for <#{channelId}> is now {Fmt.Bytes(limit)}.");
    }

    /// <summary>Daily: undecided requests older than 7 days are re-posted once a day. Never auto-approved.</summary>
    public async Task RepostStaleAsync()
    {
        var now = DateTime.UtcNow;
        await using var db = await dbf.CreateDbContextAsync();
        var stale = await db.StorageIncreaseRequests
            .Where(r => r.Status == RequestStatus.Pending && r.RequestedUtc <= now - O.StorageRequestRepostAfter)
            .ToListAsync();
        foreach (var r in stale.Where(r => r.LastRepostedUtc is null || r.LastRepostedUtc <= now.AddHours(-23)))
        {
            if (await db.AccountChannels.FindAsync(r.ChannelId) is not { } ac) continue;
            await PostToModsAsync(r, ac, repost: true);
            r.LastRepostedUtc = now;
        }
        await db.SaveChangesAsync();
    }

    public async Task<string> StatusAsync(ulong ownerId, string account)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var ac = await OwnedAsync(db, ownerId, account);
        if (ac is null) return "You have no channel by that name.";
        var pending = await db.StorageIncreaseRequests.AnyAsync(r => r.ChannelId == ac.DiscordId && r.Status == RequestStatus.Pending);
        return Usage(ac) + (pending ? "\nAn increase request is waiting for moderators." : "");
    }

    public async Task<string> UsageReportAsync(ulong? channelId)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var query = db.AccountChannels.AsNoTracking().Where(c => c.State != ChannelState.Deleted);
        if (channelId is { } id) query = query.Where(c => c.DiscordId == id);
        var rows = (await query.ToListAsync()).OrderByDescending(c => c.ImageBytesUsed).Take(20).ToList();
        if (rows.Count == 0) return "No managed channels found.";
        return string.Join('\n', rows.Select(c => $"<#{c.DiscordId}> — {Usage(c)}"));
    }

    private string Usage(AccountChannel ac)
    {
        long limit = O.LimitFor(ac.StorageLimitBytes);
        return $"{Fmt.Bytes(ac.ImageBytesUsed)} of {Fmt.Bytes(limit)} ({(double)ac.ImageBytesUsed / limit:P0})";
    }

    private void SetLimit(AccountChannel ac, long limit)
    {
        ac.StorageLimitBytes = limit;
        // Re-arm warnings below the new limit; don't repeat ones still crossed.
        ac.StorageWarnedAt = LifecycleMath.StorageThreshold(ac.ImageBytesUsed, limit, O.StorageWarnAt);
    }

    private async Task PostToModsAsync(StorageIncreaseRequest req, AccountChannel ac, bool repost)
    {
        var buttons = new ComponentBuilder()
            .WithButton("Approve", $"si-approve:{req.Id}", ButtonStyle.Success)
            .WithButton("Deny", $"si-deny:{req.Id}", ButtonStyle.Danger).Build();
        await guild.PostAsync(O.ModRequestChannelId,
            $"{guild.ModMentions} {(repost ? "**Still undecided:** " : "")}<@{req.RequesterId}> asks for more image storage in <#{ac.DiscordId}> " +
            $"(using {Usage(ac)}). Reason: {req.Reason}", buttons, allowRoleMentions: true);
    }

    private static async Task<AccountChannel?> OwnedAsync(BotDbContext db, ulong ownerId, string account) =>
        (await db.AccountChannels.Where(c => c.OwnerUserId == ownerId && c.State != ChannelState.Deleted).ToListAsync())
        .FirstOrDefault(c => c.AccountName.Equals(account, StringComparison.OrdinalIgnoreCase));
}
