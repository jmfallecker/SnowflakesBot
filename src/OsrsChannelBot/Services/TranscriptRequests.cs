using Discord;
using Microsoft.EntityFrameworkCore;
using OsrsChannelBot.Data;

namespace OsrsChannelBot.Services;

/// <summary>
/// Owner transcript requests, mod links and rehydration (spec §9 Transcript requests,
/// Reading a transcript). Owners never get a link without a mod decision or the auto-approval.
/// </summary>
public sealed class TranscriptRequests(
    IDbContextFactory<BotDbContext> dbf, GuildContext guild, TranscriptStore store, CostService cost,
    Audit audit, ILogger<TranscriptRequests> log)
{
    private BotOptions O => guild.Options;

    /// <summary>The owner's channels whose transcript can be requested right now.</summary>
    public async Task<List<AccountChannel>> EligibleAsync(ulong ownerId)
    {
        var now = DateTime.UtcNow;
        await using var db = await dbf.CreateDbContextAsync();
        var mine = await db.AccountChannels.AsNoTracking().Where(c => c.OwnerUserId == ownerId).ToListAsync();
        return mine.Where(c => c.ExportedUtc is not null && (
            c.State is ChannelState.Archived or ChannelState.Deleting
            || (c.State is ChannelState.Deleted && c.DeletedUtc > now - O.OwnerRequestWindow))).ToList();
    }

    public async Task<OpResult> RequestAsync(ulong ownerId, string account)
    {
        var ac = (await EligibleAsync(ownerId)).FirstOrDefault(c => c.AccountName.Equals(account, StringComparison.OrdinalIgnoreCase));
        if (ac is null) return OpResult.Fail("You have no channel by that name whose transcript can be requested.");

        await using var db = await dbf.CreateDbContextAsync();
        var existing = await db.TranscriptRequests.Where(r => r.ChannelId == ac.DiscordId).ToListAsync();
        if (existing.Any(r => r.Status is RequestStatus.Pending))
            return OpResult.Fail("A request for this transcript is already waiting for moderators.");
        if (existing.Count(r => r.Status is RequestStatus.Approved or RequestStatus.AutoApproved) >= O.MaxTranscriptRequestsPerChannel)
            return OpResult.Fail("This transcript has already been sent the maximum number of times.");

        var now = DateTime.UtcNow;
        var req = new TranscriptRequest
        {
            ChannelId = ac.DiscordId, RequesterId = ownerId, RequestedUtc = now,
            DueUtc = now + O.TranscriptRequestReviewWindow, Status = RequestStatus.Pending,
        };
        db.TranscriptRequests.Add(req);
        await db.SaveChangesAsync();

        var buttons = new ComponentBuilder()
            .WithButton("Approve", $"tr-approve:{req.Id}", ButtonStyle.Success)
            .WithButton("Deny", $"tr-deny:{req.Id}", ButtonStyle.Danger).Build();
        await guild.PostAsync(O.ModRequestChannelId,
            $"{guild.ModMentions} <@{ownerId}> asks for the transcript of **{ac.AccountName}** ({ac.DiscordId}). " +
            $"It will be approved automatically on {Fmt.When(req.DueUtc)} if nobody decides.", buttons, allowRoleMentions: true);
        await audit.LogAsync(ownerId, "Transcript requested", ac.DiscordId, $"request #{req.Id}");
        return new OpResult(true, $"Your request was sent to moderators. If nobody decides, it is approved on {Fmt.When(req.DueUtc)}.");
    }

    public async Task<OpResult> DecideAsync(int requestId, ulong modId, bool approve, string? denyReason)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var req = await db.TranscriptRequests.FindAsync(requestId);
        if (req is null) return OpResult.Fail("Unknown request.");
        if (req.Status is not RequestStatus.Pending) return OpResult.Fail($"This request is already {req.Status}.");
        req.Status = approve ? RequestStatus.Approved : RequestStatus.Denied;
        req.DecidedBy = modId;
        req.DecidedUtc = DateTime.UtcNow;
        req.DenyReason = denyReason;
        await db.SaveChangesAsync();
        await audit.LogAsync(modId, approve ? "Transcript request approved" : "Transcript request denied", req.ChannelId,
            $"request #{req.Id}" + (denyReason is not null ? $": {denyReason}" : ""));

        if (approve) await DeliverAsync(req.Id);
        else await guild.DmAsync(req.RequesterId, $"Your transcript request was denied by moderators. Reason: {denyReason}");
        return new OpResult(true, approve ? "Approved; the owner will get the link." : "Denied; the owner was told why.");
    }

    /// <summary>Hourly: undecided requests past DueUtc become AutoApproved.</summary>
    public async Task AutoApproveAsync()
    {
        var now = DateTime.UtcNow;
        List<int> due;
        await using (var db = await dbf.CreateDbContextAsync())
        {
            var rows = await db.TranscriptRequests.Where(r => r.Status == RequestStatus.Pending && r.DueUtc <= now).ToListAsync();
            foreach (var r in rows) { r.Status = RequestStatus.AutoApproved; r.DecidedUtc = now; }
            await db.SaveChangesAsync();
            due = rows.Select(r => r.Id).ToList();
            foreach (var r in rows)
                await audit.LogAsync(Audit.BotActor, "Transcript request auto-approved", r.ChannelId, $"request #{r.Id}");
        }
        foreach (var id in due) await DeliverAsync(id);
    }

    /// <summary>Sends the owner a read-only link, rehydrating first if the transcript is already in Archive.</summary>
    private async Task DeliverAsync(int requestId)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var req = await db.TranscriptRequests.FindAsync(requestId);
        if (req is null) return;
        var expires = DateTimeOffset.UtcNow + O.TranscriptLinkLifetime;
        try
        {
            var link = await store.TryCreateLinkAsync(req.ChannelId, expires, CancellationToken.None);
            if (link is null)
            {
                await StartRehydrationAsync(req.ChannelId, req.RequesterId, requestId);
                await guild.DmAsync(req.RequesterId, "Your transcript request was approved. The transcript is being retrieved from long-term storage; you'll get the link when it's ready (up to about 15 hours).");
                return;
            }
            await SendOwnerLinkAsync(db, req, link.Value.Link, expires.UtcDateTime);
            await cost.RecordReadAsync(link.Value.Bytes);
        }
        catch (Exception e)
        {
            log.LogError(e, "Couldn't deliver transcript request {Id}", requestId);
            await audit.AlertAsync($"Couldn't create the transcript link for request #{requestId} (channel {req.ChannelId}): {e.Message}");
        }
    }

    private async Task SendOwnerLinkAsync(BotDbContext db, TranscriptRequest req, Uri link, DateTime expires)
    {
        req.LinkUrl = link.ToString();
        req.LinkExpiresUtc = expires;
        var ok = await guild.DmAsync(req.RequesterId,
            $"Your transcript is ready: {link}\nThe link works until {Fmt.When(expires)}.");
        if (ok) req.LinkSentUtc = DateTime.UtcNow;
        await db.SaveChangesAsync();
    }

    public async Task<string> StatusAsync(ulong ownerId, string account)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var ac = await db.AccountChannels.AsNoTracking()
            .Where(c => c.OwnerUserId == ownerId).ToListAsync();
        var channel = ac.FirstOrDefault(c => c.AccountName.Equals(account, StringComparison.OrdinalIgnoreCase));
        if (channel is null) return "You have no channel by that name.";
        var req = await db.TranscriptRequests.AsNoTracking()
            .Where(r => r.ChannelId == channel.DiscordId).OrderByDescending(r => r.RequestedUtc).FirstOrDefaultAsync();
        if (req is null) return "You haven't requested this transcript.";
        return req.Status switch
        {
            RequestStatus.Pending => $"Pending. If nobody decides, it is approved on {Fmt.When(req.DueUtc)}.",
            RequestStatus.Denied => $"Denied. Reason: {req.DenyReason}",
            _ when req.LinkUrl is not null && req.LinkExpiresUtc > DateTime.UtcNow =>
                $"Approved. Link (works until {Fmt.When(req.LinkExpiresUtc!.Value)}): {req.LinkUrl}",
            _ when req.LinkUrl is not null => "Approved. The link has expired.",
            _ => "Approved. The transcript is being retrieved; the link will arrive by DM when it's ready.",
        };
    }

    /// <summary>/transcript link (mods): immediate link while in Cold, otherwise rehydrate first.</summary>
    public async Task<string> ModLinkAsync(ulong channelId, ulong modId)
    {
        if (!store.Enabled || !await store.ExistsAsync(channelId, CancellationToken.None))
            return "No transcript is stored for that channel.";
        var expires = DateTimeOffset.UtcNow + O.TranscriptLinkLifetime;
        var link = await store.TryCreateLinkAsync(channelId, expires, CancellationToken.None);
        await audit.LogAsync(modId, "Transcript link", channelId, link is null ? "rehydration started" : "link issued");
        if (link is not null)
        {
            await cost.RecordReadAsync(link.Value.Bytes);
            return $"Transcript link (works until {Fmt.When(expires.UtcDateTime)}): {link.Value.Link}";
        }
        await StartRehydrationAsync(channelId, modId, null);
        return "The transcript is in long-term storage. A readable copy is being made (up to about 15 hours); you'll get the link by DM when it's ready.";
    }

    private async Task StartRehydrationAsync(ulong channelId, ulong requestedBy, int? transcriptRequestId)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var row = new RehydrationRequest
        {
            ChannelId = channelId, RequestedBy = requestedBy, RequestedUtc = DateTime.UtcNow,
            TranscriptRequestId = transcriptRequestId,
        };
        db.RehydrationRequests.Add(row);
        await db.SaveChangesAsync();
        row.DestinationPrefix = await store.StartRehydrationAsync(channelId, row.Id, CancellationToken.None);
        await db.SaveChangesAsync();
    }

    /// <summary>Hourly: sends links for rehydrations that have finished.</summary>
    public async Task CheckRehydrationsAsync(CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var pending = await db.RehydrationRequests.Where(r => r.ReadyUtc == null && r.DestinationPrefix != "").ToListAsync(ct);
        foreach (var r in pending)
        {
            try
            {
                if (!await store.IsRehydratedAsync(r.DestinationPrefix, ct)) continue;
                var expires = DateTimeOffset.UtcNow + O.TranscriptLinkLifetime;
                var (link, bytes) = await store.CreateRehydratedLinkAsync(r.DestinationPrefix, expires, ct);
                r.ReadyUtc = DateTime.UtcNow;
                await cost.RecordReadAsync(bytes);
                if (r.TranscriptRequestId is { } reqId && await db.TranscriptRequests.FindAsync([reqId], ct) is { } req)
                    await SendOwnerLinkAsync(db, req, link, expires.UtcDateTime);
                else
                    await guild.DmAsync(r.RequestedBy, $"The transcript for channel {r.ChannelId} is ready: {link}\nThe link works until {Fmt.When(expires.UtcDateTime)}.");
                await db.SaveChangesAsync(ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogWarning(e, "Rehydration check failed for {Id}", r.Id);
            }
        }
    }

    public async Task<int> PendingRehydrationsAsync()
    {
        await using var db = await dbf.CreateDbContextAsync();
        return await db.RehydrationRequests.CountAsync(r => r.ReadyUtc == null);
    }
}
