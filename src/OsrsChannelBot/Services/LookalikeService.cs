using Discord;
using Microsoft.EntityFrameworkCore;
using OsrsChannelBot.Core;
using OsrsChannelBot.Data;
using OsrsChannelBot.DiscordApi;

namespace OsrsChannelBot.Services;

/// <summary>
/// Unmanaged categories named like a restriction's pages (spec §3 Lookalike categories). They are
/// never managed until a mod approves them.
/// </summary>
public sealed class LookalikeService(
    IDbContextFactory<BotDbContext> dbf, DiscordRest rest, GuildContext guild, OwnEvents own,
    ImportService imports, Audit audit)
{
    /// <summary>Called on category create / rename events.</summary>
    public async Task OnCategoryEventAsync(ulong categoryId, string name)
    {
        if (own.ConsumeCategoryName(name)) return;
        var snap = await rest.GetGuildChannelsAsync();
        await CheckAsync(snap, categoryId, name);
    }

    /// <summary>Daily and at startup: detect, clean up stale alerts, and send reminders.</summary>
    public async Task ScanAsync()
    {
        var snap = await rest.GetGuildChannelsAsync();
        foreach (var cat in snap.Where(c => c.IsCategory)) await CheckAsync(snap, cat.Id, cat.Name);

        await using var db = await dbf.CreateDbContextAsync();
        var now = DateTime.UtcNow;
        var alerts = await db.LookalikeAlerts.Where(a => a.Status != LookalikeStatus.Approved).ToListAsync();
        foreach (var a in alerts)
        {
            var cat = snap.FirstOrDefault(c => c.Id == a.CategoryId);
            if (cat is null) { db.LookalikeAlerts.Remove(a); continue; }
            if (a.LastRemindedUtc > now.AddHours(-23)) continue;
            a.LastRemindedUtc = now;
            await PostAsync(cat, a.HasChannels, snap.Count(c => c.ParentId == cat.Id), reminder: true);
        }
        await db.SaveChangesAsync();
    }

    private async Task CheckAsync(IReadOnlyList<GuildChannel> snap, ulong categoryId, string name)
    {
        await using var db = await dbf.CreateDbContextAsync();
        if (await db.RestrictionCategories.AnyAsync(c => c.DiscordId == categoryId)) return;
        var alert = await db.LookalikeAlerts.FindAsync(categoryId);
        var cat = snap.FirstOrDefault(c => c.Id == categoryId);
        var match = cat is null ? null : Naming.Match(name, await db.Restrictions.AsNoTracking().ToListAsync());

        if (match is null)
        {
            // Deleted or renamed out of the scheme: resolved.
            if (alert is not null) { db.LookalikeAlerts.Remove(alert); await db.SaveChangesAsync(); }
            return;
        }
        int children = snap.Count(c => c.ParentId == categoryId);
        if (alert is not null)
        {
            alert.HasChannels = children > 0;
            alert.RestrictionId = match.Value.RestrictionId;
            await db.SaveChangesAsync();
            return;
        }

        var now = DateTime.UtcNow;
        db.LookalikeAlerts.Add(new LookalikeAlert
        {
            CategoryId = categoryId, RestrictionId = match.Value.RestrictionId, HasChannels = children > 0,
            Status = LookalikeStatus.Open, DetectedUtc = now, LastRemindedUtc = now,
        });
        await db.SaveChangesAsync();
        await PostAsync(cat!, children > 0, children, reminder: false);
    }

    private async Task PostAsync(GuildChannel cat, bool hasChannels, int children, bool reminder)
    {
        var text = $"{(reminder ? "Reminder: " : "")}category **{cat.Name}** ({cat.Id}) is named like a restriction category, but the bot didn't create or adopt it, so it isn't managed.";
        if (!hasChannels)
        {
            await audit.AlertAsync(text + " Please delete it or rename it.");
            return;
        }
        var buttons = new ComponentBuilder()
            .WithButton("Approve", $"la-approve:{cat.Id}", ButtonStyle.Success)
            .WithButton("Decline", $"la-decline:{cat.Id}", ButtonStyle.Secondary).Build();
        await audit.AlertAsync(text + $" It holds {children} channels. **Approve** adopts it and stages its channels for import; **Decline** leaves it unmanaged.", buttons);
    }

    public async Task<OpResult> ApproveAsync(ulong categoryId, ulong modId)
    {
        var snap = await rest.GetGuildChannelsAsync();
        int restrictionId;
        await using (var db = await dbf.CreateDbContextAsync())
        {
            var alert = await db.LookalikeAlerts.FindAsync(categoryId);
            var cat = snap.FirstOrDefault(c => c.Id == categoryId);
            if (alert is null || cat is null) return OpResult.Fail("That alert is no longer open.");
            if (alert.Status is LookalikeStatus.Approved) return OpResult.Fail("Already approved.");
            var match = Naming.Match(cat.Name, await db.Restrictions.ToListAsync());
            if (match is null) return OpResult.Fail("The category no longer matches a restriction's naming scheme.");

            db.RestrictionCategories.Add(new RestrictionCategory
            {
                DiscordId = categoryId, RestrictionId = match.Value.RestrictionId, Kind = match.Value.Kind, Page = match.Value.Page,
            });
            db.LookalikeAlerts.Remove(alert);
            await db.SaveChangesAsync();
            restrictionId = match.Value.RestrictionId;
        }
        await imports.StageCategoryAsync(categoryId, restrictionId, modId);
        await audit.LogAsync(modId, "Lookalike approved", null, $"category {categoryId} adopted; its channels are staged");
        await guild.PostAsync(guild.Options.AuditLogChannelId, await imports.ReviewAsync());
        return new OpResult(true, "Adopted. Its channels are staged; finish with `/import apply`.");
    }

    public async Task<OpResult> DeclineAsync(ulong categoryId, ulong modId)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var alert = await db.LookalikeAlerts.FindAsync(categoryId);
        if (alert is null) return OpResult.Fail("That alert is no longer open.");
        alert.Status = LookalikeStatus.Declined;
        alert.DecidedBy = modId;
        alert.DecidedUtc = DateTime.UtcNow;
        await db.SaveChangesAsync();
        await audit.LogAsync(modId, "Lookalike declined", null, $"category {categoryId} stays unmanaged");
        return new OpResult(true, "Declined. The category stays unmanaged; you'll be reminded daily until it's deleted or renamed.");
    }
}
