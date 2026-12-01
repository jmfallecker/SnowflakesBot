using Discord;
using Discord.WebSocket;
using Microsoft.EntityFrameworkCore;
using OsrsChannelBot.Core;
using OsrsChannelBot.Data;

namespace OsrsChannelBot.Services;

/// <summary>The daily lifecycle job (spec §9): warnings, archive, transcript export and verified deletion.</summary>
public sealed class LifecycleService(
    IDbContextFactory<BotDbContext> dbf, DiscordSocketClient client, GuildContext guild, ChannelService channels,
    TranscriptBuilder builder, TranscriptStore store, CostService cost, Audit audit, ILogger<LifecycleService> log)
{
    private BotOptions O => guild.Options;
    private bool DryRun => O.LifecycleDryRun;

    public async Task RunAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        await EndExpiredExemptionsAsync(now, ct);

        List<AccountChannel> list;
        await using (var db = await dbf.CreateDbContextAsync(ct))
            list = await db.AccountChannels.AsNoTracking().Where(c => c.State != ChannelState.Deleted).ToListAsync(ct);

        foreach (var ac in list)
        {
            if (LifecycleMath.IsExempt(ac, now)) continue;
            try
            {
                switch (ac.State)
                {
                    case ChannelState.Active: await StepActiveAsync(ac, now, ct); break;
                    case ChannelState.Archived: await StepArchivedAsync(ac, now, ct); break;
                    case ChannelState.Deleting: await FinishDeleteAsync(ac.DiscordId, Audit.BotActor, ct); break;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e)
            {
                log.LogError(e, "Lifecycle step failed for {Channel}", ac.DiscordId);
            }
        }
    }

    private async Task EndExpiredExemptionsAsync(DateTime now, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var ended = await db.AccountChannels.Where(c => c.ExemptUntilUtc != null && c.ExemptUntilUtc <= now).ToListAsync(ct);
        foreach (var ac in ended)
        {
            var protect = ac.ExemptUntilUtc!.Value + O.ImportGrace;
            if (ac.ProtectedUntilUtc is null || ac.ProtectedUntilUtc < protect) ac.ProtectedUntilUtc = protect;
            ac.ExemptUntilUtc = null;
            await audit.LogAsync(Audit.BotActor, "Exemption ended", ac.DiscordId, $"protected until {Fmt.When(protect)}");
        }
        await db.SaveChangesAsync(ct);
    }

    private async Task StepActiveAsync(AccountChannel ac, DateTime now, CancellationToken ct)
    {
        var archiveAt = LifecycleMath.ArchiveDate(ac, O);
        if (now >= archiveAt)
        {
            if (DryRun) { await DryRunNote(ac, "archive"); return; }
            await channels.ArchiveAsync(ac.DiscordId, Audit.BotActor, $"idle since {Fmt.When(ac.LastOwnerPostUtc)}");
            return;
        }
        await WarnAsync(ac, WarningKind.Archive, archiveAt, O.ArchiveWarnings, now, ct);
    }

    private async Task StepArchivedAsync(AccountChannel ac, DateTime now, CancellationToken ct)
    {
        var deleteAt = LifecycleMath.DeleteDate(ac, O);
        if (now >= LifecycleMath.ExportDate(ac, O) && ac.ExportedUtc is null)
        {
            if (DryRun) await DryRunNote(ac, "export the transcript of");
            else if (!await ExportAsync(ac.DiscordId, ct)) return;
            await using var db = await dbf.CreateDbContextAsync(ct);
            ac = (await db.AccountChannels.AsNoTracking().FirstAsync(c => c.DiscordId == ac.DiscordId, ct));
        }

        if (now >= deleteAt)
        {
            if (DryRun) { await DryRunNote(ac, "delete"); return; }
            await using (var db = await dbf.CreateDbContextAsync(ct))
            {
                var row = await db.AccountChannels.FindAsync([ac.DiscordId], ct);
                if (row is null || row.State is not ChannelState.Archived) return;
                row.State = ChannelState.Deleting;
                await db.SaveChangesAsync(ct);
            }
            await FinishDeleteAsync(ac.DiscordId, Audit.BotActor, ct);
            return;
        }
        await WarnAsync(ac, WarningKind.Delete, deleteAt, O.DeleteWarnings, now, ct);
    }

    private async Task WarnAsync(AccountChannel ac, WarningKind kind, DateTime target, TimeSpan[] leads, DateTime now, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var sent = await db.WarningLogs
            .Where(w => w.ChannelId == ac.DiscordId && w.Kind == kind && w.IdlePeriodStartUtc == ac.LastOwnerPostUtc)
            .Select(w => w.Lead).ToListAsync(ct);
        var (send, mark) = LifecycleMath.DueWarning(target, leads, sent, now);
        if (send is null) return;

        var action = kind is WarningKind.Archive ? "archived" : "deleted";
        var text = $"<@{ac.OwnerUserId}> This channel will be **{action}** on {Fmt.When(target)} because you haven't posted here since {Fmt.When(ac.LastOwnerPostUtc)}. Post here to keep this channel.";
        string? transcriptNote = null;
        if (kind is WarningKind.Delete && ac.ExportedUtc is not null)
        {
            transcriptNote = $"A transcript of the channel will be kept. You can ask moderators for a copy with `/transcript request account:{ac.AccountName}` until {Fmt.When(target + O.OwnerRequestWindow)}.";
            text += "\n" + transcriptNote;
        }

        if (DryRun) { await DryRunNote(ac, $"warn ({send.Value.TotalDays:0}-day {kind.ToString().ToLowerInvariant()} warning)"); return; }

        try
        {
            await guild.PostAsync(ac.DiscordId, text);
        }
        catch (Exception e)
        {
            log.LogWarning(e, "Couldn't post warning in {Channel}", ac.DiscordId);
            return;
        }
        if (transcriptNote is not null)
            await guild.DmAsync(ac.OwnerUserId, $"Your channel for **{ac.AccountName}** will be deleted on {Fmt.When(target)}. Post in <#{ac.DiscordId}> to keep it.\n{transcriptNote}");

        foreach (var lead in mark)
            db.WarningLogs.Add(new WarningLog
            {
                ChannelId = ac.DiscordId, Kind = kind, Lead = lead, IdlePeriodStartUtc = ac.LastOwnerPostUtc, SentUtc = now,
            });
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Builds and uploads the transcript (spec §9 Export). No link is sent.</summary>
    public async Task<bool> ExportAsync(ulong channelId, CancellationToken ct)
    {
        try
        {
            if (!store.Enabled) throw new InvalidOperationException("Transcript storage isn't configured.");
            await using var db = await dbf.CreateDbContextAsync(ct);
            var ac = await db.AccountChannels.FindAsync([channelId], ct) ?? throw new InvalidOperationException("Unknown channel.");
            if (await client.Rest.GetChannelAsync(channelId) is not IMessageChannel ch)
                throw new InvalidOperationException("Channel not found in Discord.");

            var bundle = await builder.BuildAsync(ch, ac, ct);
            try
            {
                await store.UploadAsync(channelId, bundle.Files, ct);
            }
            finally
            {
                TryDelete(bundle.WorkDir);
            }
            ac.TranscriptUri = store.UriFor(channelId);
            ac.ExportedUtc = DateTime.UtcNow;
            ac.ExportLastMessageId = bundle.LastMessageId;
            await db.SaveChangesAsync(ct);
            await cost.RecordUploadAsync(channelId, bundle.TotalBytes);
            await audit.LogAsync(Audit.BotActor, "Transcript exported", channelId,
                $"{bundle.Files.Count} files, {Fmt.Bytes(bundle.TotalBytes)}" +
                (bundle.ImagesOverLimit > 0 ? $", {bundle.ImagesOverLimit} images over the limit kept as links" : ""));
            return true;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogError(e, "Transcript export failed for {Channel}", channelId);
            await audit.AlertAsync($"Transcript export failed for <#{channelId}> ({channelId}): {e.Message}. It will be retried on the next run.");
            return false;
        }
    }

    /// <summary>
    /// Deleting → Deleted (spec §9 At deletion): rebuild if anything was posted after the export,
    /// verify every blob against the manifest, then delete. Never deletes without a verified transcript.
    /// </summary>
    public async Task<OpResult> FinishDeleteAsync(ulong channelId, ulong actor, CancellationToken ct)
    {
        AccountChannel ac;
        await using (var db = await dbf.CreateDbContextAsync(ct))
            ac = await db.AccountChannels.AsNoTracking().FirstAsync(c => c.DiscordId == channelId, ct);
        if (ac.State is not ChannelState.Deleting) return OpResult.Fail($"Channel is {ac.State}.");

        bool rebuild = ac.ExportedUtc is null || !await store.ExistsAsync(channelId, ct);
        if (!rebuild && await client.Rest.GetChannelAsync(channelId) is IMessageChannel ch)
        {
            var newer = await ch.GetMessagesAsync(ac.ExportLastMessageId ?? 0, Direction.After, 1).FlattenAsync();
            rebuild = newer.Any();
        }
        if (rebuild && !await ExportAsync(channelId, ct))
            return OpResult.Fail("Transcript export failed; the channel was not deleted.");

        var (ok, detail, bytes) = await store.VerifyAsync(channelId, ct);
        if (!ok)
        {
            await audit.AlertAsync($"Transcript verification failed for <#{channelId}> ({channelId}): {detail}. The channel was **not** deleted; it will be retried on the next run.");
            return OpResult.Fail($"Transcript verification failed: {detail}");
        }

        await guild.PostAsync(O.TranscriptLogChannelId,
            $"Transcript for **{ac.AccountName}** ({channelId}, owner <@{ac.OwnerUserId}>) verified: {detail}. Stored at `{store.UriFor(channelId)}`. Deleting the channel.");
        await channels.DeleteVerifiedAsync(channelId, actor, $"transcript verified ({detail})");
        return new OpResult(true, $"Transcript verified ({detail}); channel deleted.");
    }

    private Task DryRunNote(AccountChannel ac, string action) =>
        audit.LogAsync(Audit.BotActor, "Dry run", ac.DiscordId, $"would {action} `{ac.AccountName}`");

    private static void TryDelete(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (IOException) { }
    }
}
