using System.Text;
using Microsoft.EntityFrameworkCore;
using OsrsChannelBot.Core;
using OsrsChannelBot.Data;
using OsrsChannelBot.DiscordApi;

namespace OsrsChannelBot.Services;

/// <summary>/audit: capacity, category fill, mismatches, pending warnings, rehydrations and cost.</summary>
public sealed class AuditReport(
    IDbContextFactory<BotDbContext> dbf, DiscordRest rest, GuildContext guild, Settings settings,
    TranscriptRequests transcripts, CostService cost)
{
    private BotOptions O => guild.Options;

    public async Task<string> BuildAsync()
    {
        var snap = await rest.GetGuildChannelsAsync();
        var byId = snap.ToDictionary(c => c.Id);
        await using var db = await dbf.CreateDbContextAsync();
        var restrictions = await db.Restrictions.AsNoTracking().ToDictionaryAsync(r => r.Id);
        var cats = await db.RestrictionCategories.AsNoTracking().ToListAsync();
        var channels = await db.AccountChannels.AsNoTracking().Where(c => c.State != ChannelState.Deleted).ToListAsync();
        var staged = await db.ImportItems.AsNoTracking().ToListAsync();
        var sb = new StringBuilder("**Audit**\n");

        sb.Append($"Capacity: **{snap.Count}/{O.MaxServerChannels}** channels ({(double)snap.Count / O.MaxServerChannels:P0}; alert at {O.CapacityAlertThreshold:P0}).\n");
        sb.Append($"Managed channels: {channels.Count(c => c.State is ChannelState.Active)} active, " +
                  $"{channels.Count(c => c.State is ChannelState.Archived)} archived, {channels.Count(c => c.State is ChannelState.Deleting)} deleting.\n");
        var anchor = await settings.GetAnchorAsync();
        sb.Append($"Anchor: {(anchor is { } a ? $"<#{a}>" : "none (bottom of the list)")}. Lifecycle dry run: {(O.LifecycleDryRun ? "**on**" : "off")}.\n");

        sb.Append("\n**Categories**\n");
        foreach (var c in cats.OrderBy(c => c.Kind).ThenBy(c => restrictions.GetValueOrDefault(c.RestrictionId)?.Name ?? "", NaturalComparer.Instance).ThenBy(c => c.Page))
        {
            var name = byId.TryGetValue(c.DiscordId, out var ch) ? ch.Name : "(missing)";
            sb.Append($"• {name}: {snap.Count(s => s.ParentId == c.DiscordId)}/{O.PageSize}\n");
        }

        var mismatches = new List<string>();
        var managedCatIds = cats.Select(c => c.DiscordId).ToHashSet();
        var tracked = channels.Select(c => c.DiscordId).Concat(staged.Select(s => s.ChannelId)).ToHashSet();
        foreach (var s in snap.Where(s => s.ParentId is { } p && managedCatIds.Contains(p) && !tracked.Contains(s.Id)))
            mismatches.Add($"<#{s.Id}> sits in a managed category but isn't tracked");
        foreach (var c in channels.Where(c => !byId.ContainsKey(c.DiscordId)))
            mismatches.Add($"`{c.AccountName}` ({c.DiscordId}) no longer exists in Discord");
        foreach (var c in channels.Where(c => byId.TryGetValue(c.DiscordId, out var ch) &&
                                              (ch.ParentId is not { } p || !managedCatIds.Contains(p))))
            mismatches.Add($"<#{c.DiscordId}> is outside its restriction's categories (fixed on the next reconcile)");
        sb.Append($"\n**Mismatches:** {(mismatches.Count == 0 ? "none" : "")}\n");
        foreach (var m in mismatches.Take(25)) sb.Append($"• {m}\n");
        if (mismatches.Count > 25) sb.Append($"…and {mismatches.Count - 25} more\n");

        if (staged.Count > 0)
        {
            sb.Append($"\n**Waiting for import:** {staged.Count} channels (their restrictions aren't re-sorted until done)\n");
            foreach (var s in staged.Take(25)) sb.Append($"• <#{s.ChannelId}>\n");
        }

        var now = DateTime.UtcNow;
        var soon = channels.Where(c => !LifecycleMath.IsExempt(c, now)).Select(c => c.State is ChannelState.Active
                ? (c, Action: "archive", At: LifecycleMath.ArchiveDate(c, O))
                : (c, Action: "delete", At: LifecycleMath.DeleteDate(c, O)))
            .Where(x => x.At <= now.AddDays(14)).OrderBy(x => x.At).ToList();
        sb.Append($"\n**Due within 14 days:** {soon.Count}\n");
        foreach (var x in soon.Take(20)) sb.Append($"• <#{x.c.DiscordId}> {x.Action} {Fmt.When(x.At)}\n");

        sb.Append($"\nPending rehydrations: {await transcripts.PendingRehydrationsAsync()}\n");
        var latest = await cost.LatestAsync();
        sb.Append(latest is null
            ? "Cost estimate: not computed yet.\n"
            : $"Cost estimate this month: **${latest.EstimatedMonthUsd:0.00}** (Cold {Fmt.Bytes(latest.ColdBytes)}, Archive {Fmt.Bytes(latest.ArchiveBytes)}, as of {latest.DayUtc:yyyy-MM-dd}; alert at ${O.CostAlertUsd:0.00}).\n");
        return sb.ToString();
    }
}
