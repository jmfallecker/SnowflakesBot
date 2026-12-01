using System.Net;
using Microsoft.EntityFrameworkCore;
using OsrsChannelBot.Core;
using OsrsChannelBot.Data;
using OsrsChannelBot.DiscordApi;

namespace OsrsChannelBot.Services;

/// <summary>
/// Makes Discord match the layout the database calls for (spec §6). Only runs inside the
/// <see cref="StructuralQueue"/>. Idempotent: a second run on a correct layout changes nothing.
/// </summary>
public sealed class Reconciler(
    IDbContextFactory<BotDbContext> dbf, DiscordRest rest, GuildContext guild, OwnEvents own,
    Settings settings, Audit audit, ILogger<Reconciler> log)
{
    private BotOptions O => guild.Options;

    public async Task RunAsync(IReadOnlyCollection<int> dirty, CancellationToken ct)
    {
        int created = 0, moved = 0, reparented = 0, renamed = 0, deleted = 0, permsFixed = 0, catsMoved = 0;
        bool fellBack = false;

        for (int round = 0; ; round++)
        {
            if (round == 5) throw new InvalidOperationException("Reconcile did not converge after 5 rounds.");
            var snap = await rest.GetGuildChannelsAsync(ct);
            await using var db = await dbf.CreateDbContextAsync(ct);
            var input = await BuildInputAsync(db, snap);
            var plan = LayoutPlanner.Plan(input);

            if (plan.Create.Count > 0)
            {
                foreach (var c in plan.Create)
                {
                    await CreateCategoryAsync(db, snap, input.Restrictions.First(r => r.Id == c.RestrictionId), c.Kind, c.Page, ct);
                    created++;
                }
                continue;
            }

            foreach (var r in plan.Renames)
            {
                own.ExpectCategoryName(r.Name);
                own.ExpectRename(r.CategoryId);
                await rest.ModifyChannelAsync(r.CategoryId, name: r.Name, ct: ct);
                var row = await db.RestrictionCategories.FindAsync([r.CategoryId], ct);
                if (row is not null) row.Page = r.Page;
                renamed++;
            }
            await db.SaveChangesAsync(ct);

            if (plan.Placements.Count > 0)
            {
                fellBack = await ApplyPlacementsAsync(snap, input, plan, ct);
                moved = plan.Placements.Count;
                reparented = plan.Placements.Count(p => p.ParentChanged);
            }

            var after = await rest.GetGuildChannelsAsync(ct);
            permsFixed = await EnsurePermissionsAsync(db, after, input.Blocked, ct);

            var deletedIds = new HashSet<ulong>();
            foreach (var id in plan.Delete)
            {
                if (after.Any(c => c.ParentId == id))
                {
                    log.LogWarning("Category {Id} should be removed but still holds channels; leaving it", id);
                    continue;
                }
                own.ExpectDelete(id);
                await rest.DeleteChannelAsync(id, ct);
                var row = await db.RestrictionCategories.FindAsync([id], ct);
                if (row is not null) db.RestrictionCategories.Remove(row);
                deletedIds.Add(id);
                deleted++;
            }
            await db.SaveChangesAsync(ct);

            var catUpdates = plan.CategoryPositions.Where(p => !deletedIds.Contains(p.CategoryId))
                .Select(p => new DiscordRest.PositionUpdate(p.CategoryId, p.Position, null, null)).ToList();
            if (catUpdates.Count > 0)
            {
                await rest.UpdatePositionsAsync(catUpdates, ct);
                catsMoved = catUpdates.Count;
            }
            break;
        }

        if (created + moved + renamed + deleted + permsFixed + catsMoved > 0)
        {
            var detail = $"created {created} categories, moved {moved} channels ({reparented} to another category" +
                         (fellBack ? ", one at a time after Discord rejected the bulk update" : "") +
                         $"), renamed {renamed}, deleted {deleted} empty categories, fixed permissions on {permsFixed}, " +
                         $"repositioned {catsMoved} categories";
            await audit.LogAsync(Audit.BotActor, "Reconcile", null, detail);
        }
        else
        {
            log.LogDebug("Reconcile of {Dirty} found nothing to change", string.Join(',', dirty));
        }
    }

    /// <summary>
    /// Creates a category for a restriction page and records it. Also used by requests that need a
    /// fresh page before the channel is created (spec §6 "New channels").
    /// </summary>
    public async Task<ulong> CreateCategoryAsync(
        BotDbContext db, IReadOnlyList<GuildChannel> snap, Restriction r, CategoryKind kind, int page, CancellationToken ct)
    {
        var name = Naming.Category(r.Name, kind, page);
        var template = kind is CategoryKind.Archive
            ? Permissions.ArchiveCategory(guild.PermContext)
            : ActiveTemplate(db, snap, r.Id);
        own.ExpectCategoryName(name);
        var created = await rest.CreateChannelAsync(name, ChannelTypes.Category, null, template, ct);
        db.RestrictionCategories.Add(new RestrictionCategory
        {
            DiscordId = created.Id, RestrictionId = r.Id, Kind = kind, Page = page,
        });
        await db.SaveChangesAsync(ct);
        log.LogInformation("Created category {Name} ({Id})", name, created.Id);
        return created.Id;
    }

    /// <summary>The restriction's Active permission template: the overwrites of its first Active category.</summary>
    public static IReadOnlyList<OverwriteSpec> ActiveTemplate(BotDbContext db, IReadOnlyList<GuildChannel> snap, int restrictionId)
    {
        var first = db.RestrictionCategories.AsNoTracking()
            .Where(c => c.RestrictionId == restrictionId && c.Kind == CategoryKind.Active)
            .AsEnumerable()
            .Select(c => snap.FirstOrDefault(s => s.Id == c.DiscordId) is { } s ? (c.Page, s) : default)
            .Where(x => x.s is not null)
            .OrderBy(x => x.Page).ThenBy(x => x.s.Position)
            .Select(x => x.s)
            .FirstOrDefault();
        return first?.Overwrites ?? [];
    }

    /// <summary>Desired overwrites for an account channel in its current state (spec §7, §9).</summary>
    public List<OverwriteSpec> DesiredOverwrites(
        AccountChannel ac, IReadOnlyList<OverwriteSpec> template, IEnumerable<OverwriteSpec> current) =>
        ac.State is ChannelState.Active
            ? Permissions.ActiveChannel(guild.PermContext, template, ac.OwnerUserId, ac.AllowOthersToPost, current)
            : Permissions.ArchivedChannel(guild.PermContext, template, ac.OwnerUserId, current);

    /// <summary>Applies the state's permissions to one channel now (before a move, so it's never briefly exposed).</summary>
    public async Task ApplyChannelPermissionsAsync(BotDbContext db, AccountChannel ac, CancellationToken ct)
    {
        var snap = await rest.GetGuildChannelsAsync(ct);
        if (snap.FirstOrDefault(c => c.Id == ac.DiscordId) is not { } ch) return;
        var desired = DesiredOverwrites(ac, ActiveTemplate(db, snap, ac.RestrictionId), ch.Overwrites);
        if (!Permissions.SameSet(desired, ch.Overwrites))
            await rest.ModifyChannelAsync(ac.DiscordId, overwrites: desired, ct: ct);
    }

    private async Task<PlanInput> BuildInputAsync(BotDbContext db, IReadOnlyList<GuildChannel> snap)
    {
        var present = snap.Select(c => c.Id).ToHashSet();

        // Managed categories deleted by hand: forget them; the plan recreates what's needed.
        var gone = await db.RestrictionCategories.Where(c => !present.Contains(c.DiscordId)).ToListAsync();
        if (gone.Count > 0)
        {
            db.RestrictionCategories.RemoveRange(gone);
            await db.SaveChangesAsync();
            await audit.LogAsync(Audit.BotActor, "Category missing", null,
                $"{gone.Count} managed categories no longer exist in Discord and were forgotten");
        }

        var anchor = await settings.GetAnchorAsync();
        if (anchor is { } a && !present.Contains(a))
        {
            await settings.SetAnchorAsync(null);
            await audit.AlertAsync($"The layout anchor category ({a}) was deleted. The managed block now sits at the bottom of the channel list; set a new anchor with `/layout anchor set`.");
            anchor = null;
        }

        var restrictions = await db.Restrictions.AsNoTracking().ToListAsync();
        var managed = await db.RestrictionCategories.AsNoTracking().ToListAsync();
        var channels = await db.AccountChannels.AsNoTracking()
            .Where(c => c.State != ChannelState.Deleted)
            .Select(c => new LayoutChannel(c.DiscordId, c.RestrictionId,
                c.State == ChannelState.Active ? CategoryKind.Active : CategoryKind.Archive))
            .ToListAsync();
        var blocked = (await db.ImportItems.AsNoTracking().Select(i => i.RestrictionId).Distinct().ToListAsync()).ToHashSet();

        return new PlanInput(snap, restrictions, managed, channels, blocked, anchor, O.PageSize);
    }

    /// <returns>True if the one-at-a-time fallback was used.</returns>
    private async Task<bool> ApplyPlacementsAsync(
        IReadOnlyList<GuildChannel> snap, PlanInput input, LayoutPlan plan, CancellationToken ct)
    {
        foreach (var p in plan.Placements.Where(p => p.ParentChanged)) own.ExpectParent(p.ChannelId, p.ParentId);

        var bulk = plan.Placements.Select(p => new DiscordRest.PositionUpdate(
            p.ChannelId, p.Position, p.ParentChanged ? p.ParentId : null, p.ParentChanged ? false : null)).ToList();
        try
        {
            await rest.UpdatePositionsAsync(bulk, ct);
            return false;
        }
        catch (DiscordRestException e) when (e.Status is HttpStatusCode.BadRequest)
        {
            log.LogWarning("Bulk position update rejected ({Message}); moving channels one at a time", e.Message);
        }

        var counts = snap.Where(c => c.ParentId is not null).GroupBy(c => c.ParentId!.Value)
            .ToDictionary(g => g.Key, g => g.Count());
        var parents = snap.ToDictionary(c => c.Id, c => c.ParentId);
        var pageOf = input.Managed.ToDictionary(m => m.DiscordId, m => m.Page);
        var order = SafeMoveOrder.Order(counts, parents, plan.Placements, pageOf,
            input.Managed.Select(m => m.DiscordId).ToList(), O.PageSize);

        foreach (var m in order)
        {
            own.ExpectParent(m.ChannelId, m.ParentId);
            await rest.UpdatePositionsAsync([new DiscordRest.PositionUpdate(m.ChannelId, null, m.ParentId, false)], ct);
        }
        await rest.UpdatePositionsAsync(
            plan.Placements.Select(p => new DiscordRest.PositionUpdate(p.ChannelId, p.Position, null, null)), ct);
        return true;
    }

    private async Task<int> EnsurePermissionsAsync(
        BotDbContext db, IReadOnlyList<GuildChannel> snap, IReadOnlySet<int> blocked, CancellationToken ct)
    {
        int fixedCount = 0;
        var byId = snap.ToDictionary(c => c.Id);
        var managed = await db.RestrictionCategories.AsNoTracking().ToListAsync(ct);

        // Category templates: later Active pages copy page 1; archive pages are hidden.
        foreach (var group in managed.GroupBy(m => (m.RestrictionId, m.Kind)))
        {
            if (blocked.Contains(group.Key.RestrictionId)) continue;
            var desired = group.Key.Kind is CategoryKind.Archive
                ? Permissions.ArchiveCategory(guild.PermContext)
                : ActiveTemplate(db, snap, group.Key.RestrictionId).ToList();
            foreach (var cat in group)
            {
                if (!byId.TryGetValue(cat.DiscordId, out var ch)) continue;
                if (group.Key.Kind is CategoryKind.Active && cat.Page == group.Min(g => g.Page)) continue;
                if (Permissions.SameSet(desired, ch.Overwrites)) continue;
                await rest.ModifyChannelAsync(cat.DiscordId, overwrites: desired, ct: ct);
                fixedCount++;
            }
        }

        var channels = await db.AccountChannels.AsNoTracking()
            .Where(c => c.State != ChannelState.Deleted).ToListAsync(ct);
        var templates = new Dictionary<int, IReadOnlyList<OverwriteSpec>>();
        foreach (var ac in channels)
        {
            if (blocked.Contains(ac.RestrictionId) || !byId.TryGetValue(ac.DiscordId, out var ch)) continue;
            if (!templates.TryGetValue(ac.RestrictionId, out var template))
                templates[ac.RestrictionId] = template = ActiveTemplate(db, snap, ac.RestrictionId);
            var desired = DesiredOverwrites(ac, template, ch.Overwrites);
            if (Permissions.SameSet(desired, ch.Overwrites)) continue;
            await rest.ModifyChannelAsync(ac.DiscordId, overwrites: desired, ct: ct);
            fixedCount++;
        }
        return fixedCount;
    }
}
