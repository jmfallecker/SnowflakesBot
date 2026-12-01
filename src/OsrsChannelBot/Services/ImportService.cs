using System.Text;
using Discord;
using Discord.WebSocket;
using Microsoft.EntityFrameworkCore;
using OsrsChannelBot.Core;
using OsrsChannelBot.Data;
using OsrsChannelBot.DiscordApi;

namespace OsrsChannelBot.Services;

/// <summary>
/// Importing existing channels (spec §11). Staging changes nothing in Discord; only
/// <see cref="ApplyAsync"/> does, through the queue.
/// </summary>
public sealed class ImportService(
    IDbContextFactory<BotDbContext> dbf, DiscordRest rest, DiscordSocketClient client, GuildContext guild,
    StructuralQueue queue, Reconciler reconciler, ActivityTracker tracker, OwnEvents own, Audit audit,
    ILogger<ImportService> log)
{
    private BotOptions O => guild.Options;
    private const ImportFlags Unresolved = ImportFlags.NoOwner | ImportFlags.MultipleOwners | ImportFlags.DuplicateAccount;

    public async Task<OpResult> StageCategoryAsync(ulong categoryId, int restrictionId, ulong modId)
    {
        var snap = await rest.GetGuildChannelsAsync();
        var children = snap.Where(c => c.ParentId == categoryId && c.Type == ChannelTypes.Text).ToList();
        int staged = 0;
        foreach (var ch in children)
            if ((await StageAsync(snap, ch, categoryId, restrictionId, modId, null, null, null)).Ok) staged++;
        await RecomputeFlagsAsync();
        return new OpResult(true, $"Staged {staged} of {children.Count} channels. Review with `/import review`.");
    }

    public async Task<OpResult> StageChannelAsync(
        ulong channelId, int restrictionId, ulong modId, ulong? owner, string? account, bool? open)
    {
        var snap = await rest.GetGuildChannelsAsync();
        var ch = snap.FirstOrDefault(c => c.Id == channelId && c.Type == ChannelTypes.Text);
        if (ch is null) return OpResult.Fail("That text channel doesn't exist.");
        var r = await StageAsync(snap, ch, ch.ParentId ?? 0, restrictionId, modId, owner, account, open);
        await RecomputeFlagsAsync();
        return r;
    }

    private async Task<OpResult> StageAsync(
        IReadOnlyList<GuildChannel> snap, GuildChannel ch, ulong sourceCategory, int restrictionId, ulong modId,
        ulong? owner, string? account, bool? open)
    {
        await using var db = await dbf.CreateDbContextAsync();
        if (await db.AccountChannels.AnyAsync(c => c.DiscordId == ch.Id && c.State != ChannelState.Deleted))
            return OpResult.Fail($"<#{ch.Id}> is already managed.");

        var item = await db.ImportItems.FindAsync(ch.Id);
        bool isNew = item is null;
        item ??= new ImportItem { ChannelId = ch.Id, StagedUtc = DateTime.UtcNow };
        item.StagedBy = modId;
        item.SourceCategoryId = isNew ? sourceCategory : item.SourceCategoryId;
        item.RestrictionId = restrictionId;

        var members = ch.Overwrites.Where(o => o.Type is OverwriteType.Member && o.Id != guild.BotUserId).ToList();
        if (owner is not null) item.OwnerUserId = owner;
        else if (isNew) item.OwnerUserId = members.Count == 1 ? members[0].Id : null;
        if (account is not null) item.AccountName = account.Trim();
        else if (isNew) item.AccountName = ch.Name;

        ulong everyoneBase = guild.Guild.EveryoneRole.Permissions.RawValue;
        var ev = ch.Overwrites.FirstOrDefault(o => o.Id == O.GuildId);
        bool Can(ulong bit) => ((everyoneBase & bit) != 0 && (ev is null || (ev.Deny & bit) == 0)) || (ev is not null && (ev.Allow & bit) != 0);
        bool everyoneSees = Can(Permissions.ViewChannel);
        var ownerOw = item.OwnerUserId is { } oid ? ch.Overwrites.FirstOrDefault(o => o.Id == oid) : null;
        bool ownerSees = everyoneSees || (ownerOw is not null && (ownerOw.Allow & Permissions.ViewChannel) != 0);
        if (isNew || owner is not null)
            item.State = !everyoneSees && ownerSees ? ChannelState.Archived : ChannelState.Active;
        if (open is not null) item.AllowOthersToPost = open.Value;
        else if (isNew) item.AllowOthersToPost = Can(Permissions.SendMessages);

        // Ownership ambiguity is only a flag while nobody has named an owner.
        item.Flags = owner is null && item.OwnerUserId is null
            ? (members.Count == 0 ? ImportFlags.NoOwner : ImportFlags.MultipleOwners)
            : ImportFlags.None;
        var extras = ch.Overwrites.Where(o => o.Id != O.GuildId && o.Id != item.OwnerUserId && o.Id != guild.BotUserId
                                              && !O.ModeratorRoleIds.Contains(o.Id)).ToList();
        item.FlagDetail = extras.Count == 0 ? null
            : "extra overrides: " + string.Join(", ", extras.Select(o => o.Type is OverwriteType.Role ? $"<@&{o.Id}>" : $"<@{o.Id}>"));
        if (extras.Count > 0) item.Flags |= ImportFlags.ExtraOverrides;

        if (isNew) db.ImportItems.Add(item);
        await db.SaveChangesAsync();
        return new OpResult(true, $"Staged <#{ch.Id}>.");
    }

    /// <summary>Flags that depend on the whole staged set: duplicate names and owners over the limit.</summary>
    private async Task RecomputeFlagsAsync()
    {
        await using var db = await dbf.CreateDbContextAsync();
        var items = await db.ImportItems.ToListAsync();
        var live = await db.AccountChannels.AsNoTracking()
            .Where(c => c.State == ChannelState.Active || c.State == ChannelState.Archived).ToListAsync();
        foreach (var it in items)
        {
            it.Flags &= ~(ImportFlags.DuplicateAccount | ImportFlags.OwnerOverLimit);
            var name = Naming.ChannelName(it.AccountName);
            if (live.Any(c => Naming.ChannelName(c.AccountName) == name)
                || items.Any(o => o != it && Naming.ChannelName(o.AccountName) == name))
                it.Flags |= ImportFlags.DuplicateAccount;
            if (it.OwnerUserId is { } owner &&
                live.Count(c => c.OwnerUserId == owner) + items.Count(o => o.OwnerUserId == owner) > O.MaxChannelsPerUser)
                it.Flags |= ImportFlags.OwnerOverLimit;
        }
        await db.SaveChangesAsync();
    }

    public async Task<OpResult> SkipAsync(ulong channelId)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var item = await db.ImportItems.FindAsync(channelId);
        if (item is null) return OpResult.Fail("That channel isn't staged.");
        db.ImportItems.Remove(item);
        await db.SaveChangesAsync();
        await RecomputeFlagsAsync();
        return new OpResult(true, $"Removed <#{channelId}> from the staged import.");
    }

    public async Task<OpResult> CancelAsync(ulong modId)
    {
        await using var db = await dbf.CreateDbContextAsync();
        int n = await db.ImportItems.ExecuteDeleteAsync();
        await audit.LogAsync(modId, "Import cancelled", null, $"{n} staged channels discarded");
        queue.MarkDirty();
        return new OpResult(true, $"Discarded {n} staged channels.");
    }

    /// <summary>/import review: read-only report (spec §11). Changes nothing.</summary>
    public async Task<string> ReviewAsync()
    {
        await using var db = await dbf.CreateDbContextAsync();
        var items = await db.ImportItems.AsNoTracking().ToListAsync();
        if (items.Count == 0) return "Nothing is staged.";
        var restrictions = await db.Restrictions.AsNoTracking().ToDictionaryAsync(r => r.Id);
        var live = await db.AccountChannels.AsNoTracking().Where(c => c.State != ChannelState.Deleted).ToListAsync();
        var managedCats = await db.RestrictionCategories.AsNoTracking().ToListAsync();
        var snap = await rest.GetGuildChannelsAsync();
        var names = snap.ToDictionary(c => c.Id, c => c.Name);
        var now = DateTime.UtcNow;

        // Where each staged channel would land: sort it among the restriction's existing channels.
        var placement = new Dictionary<ulong, string>();
        int extraCategories = 0;
        foreach (var g in items.GroupBy(i => (i.RestrictionId, Kind: i.State is ChannelState.Active ? CategoryKind.Active : CategoryKind.Archive)))
        {
            var all = live.Where(c => c.RestrictionId == g.Key.RestrictionId &&
                                      (c.State is ChannelState.Active ? CategoryKind.Active : CategoryKind.Archive) == g.Key.Kind)
                .Select(c => (Id: c.DiscordId, Name: names.GetValueOrDefault(c.DiscordId, c.AccountName)))
                .Concat(g.Select(i => (Id: i.ChannelId, Name: names.GetValueOrDefault(i.ChannelId, i.AccountName))))
                .ToList();
            all.Sort((a, b) => NaturalComparer.CompareChannels(a.Name, a.Id, b.Name, b.Id));
            var rname = restrictions.TryGetValue(g.Key.RestrictionId, out var r) ? r.Name : "?";
            for (int k = 0; k < all.Count; k++)
                placement[all[k].Id] = $"{Naming.Category(rname, g.Key.Kind, k / O.PageSize + 1)} #{k % O.PageSize + 1}";
            int pages = (all.Count + O.PageSize - 1) / O.PageSize;
            int have = managedCats.Count(m => m.RestrictionId == g.Key.RestrictionId && m.Kind == g.Key.Kind);
            extraCategories += Math.Max(0, pages - have);
        }

        var sb = new StringBuilder("**Import review** (nothing has changed yet)\n");
        foreach (var it in items.OrderBy(i => names.GetValueOrDefault(i.ChannelId, i.AccountName), NaturalComparer.Instance))
        {
            var rname = restrictions.TryGetValue(it.RestrictionId, out var r) ? r.Name : "?";
            DateTime? last = null;
            if (it.OwnerUserId is { } owner && await client.Rest.GetChannelAsync(it.ChannelId) is IMessageChannel ch)
                last = await LastPostByAsync(ch, owner);
            var probe = new AccountChannel
            {
                LastOwnerPostUtc = last ?? SnowflakeUtils.FromSnowflake(it.ChannelId).UtcDateTime,
                ProtectedUntilUtc = now + O.ImportGrace,
                ArchivedUtc = it.State is ChannelState.Archived ? now : null,
            };
            var next = it.State is ChannelState.Active
                ? $"archive {Fmt.When(LifecycleMath.ArchiveDate(probe, O))}"
                : $"delete {Fmt.When(LifecycleMath.DeleteDate(probe, O))}";
            sb.Append($"• <#{it.ChannelId}> owner {(it.OwnerUserId is { } o ? $"<@{o}>" : "**?**")}, `{it.AccountName}`, {rname}, " +
                      $"posting {(it.AllowOthersToPost ? "open" : "closed")}, {it.State}, last owner post " +
                      $"{(last is { } l ? Fmt.When(l) : "never")}, {next} → {placement.GetValueOrDefault(it.ChannelId, "?")}");
            if (it.Flags is not ImportFlags.None)
                sb.Append($" ⚠ {it.Flags}{(it.FlagDetail is not null ? $" ({it.FlagDetail})" : "")}");
            sb.Append('\n');
        }
        int unresolved = items.Count(i => (i.Flags & Unresolved) != 0);
        sb.Append($"\n**Totals:** {items.Count} staged, {unresolved} unresolved, " +
                  $"{items.Count(i => i.State is ChannelState.Archived)} archived. " +
                  $"Server channels after import: about {snap.Count + extraCategories}/{O.MaxServerChannels}.");
        return sb.ToString();
    }

    public async Task<OpResult> ApplyAsync(bool skipUnresolved, ulong modId)
    {
        await using (var db = await dbf.CreateDbContextAsync())
        {
            var unresolved = await db.ImportItems.Where(i => (i.Flags & Unresolved) != 0).ToListAsync();
            if (unresolved.Count > 0 && !skipUnresolved)
                return OpResult.Fail($"{unresolved.Count} staged channels are unresolved: " +
                    string.Join(", ", unresolved.Select(u => $"<#{u.ChannelId}>")) +
                    ". Fix them with `/import channel`, skip them, or run `/import apply skip-unresolved:true`.");
        }

        return await queue.EnqueueAsync("import apply", async ct =>
        {
            await using var db = await dbf.CreateDbContextAsync(ct);
            var items = await db.ImportItems.ToListAsync(ct);
            var skipped = items.Where(i => (i.Flags & Unresolved) != 0 || i.OwnerUserId is null).ToList();
            db.ImportItems.RemoveRange(skipped);
            var todo = items.Except(skipped).ToList();
            var restrictions = await db.Restrictions.ToListAsync(ct);
            var managed = (await db.RestrictionCategories.Select(c => c.DiscordId).ToListAsync(ct)).ToHashSet();
            var snap = await rest.GetGuildChannelsAsync(ct);
            var now = DateTime.UtcNow;
            var sources = new HashSet<ulong>();

            foreach (var it in todo)
            {
                if (snap.All(c => c.Id != it.ChannelId)) { db.ImportItems.Remove(it); continue; }
                var ac = new AccountChannel
                {
                    DiscordId = it.ChannelId, OwnerUserId = it.OwnerUserId!.Value, AccountName = it.AccountName,
                    RestrictionId = it.RestrictionId, AllowOthersToPost = it.AllowOthersToPost, State = it.State,
                    CreatedUtc = SnowflakeUtils.FromSnowflake(it.ChannelId).UtcDateTime,
                    ImportedUtc = now, ProtectedUntilUtc = now + O.ImportGrace,
                    ArchivedUtc = it.State is ChannelState.Archived ? now : null,
                };
                ac.LastOwnerPostUtc = ac.CreatedUtc;
                db.AccountChannels.Add(ac);
                await ScanHistoryAsync(db, ac, ct);
                db.ImportItems.Remove(it);

                // A source category in the naming scheme becomes one of the restriction's pages;
                // any other source category is deleted once it's empty.
                if (it.SourceCategoryId != 0 && !managed.Contains(it.SourceCategoryId) &&
                    snap.FirstOrDefault(c => c.Id == it.SourceCategoryId) is { } src)
                {
                    if (Naming.Match(src.Name, restrictions) is { } m)
                    {
                        db.RestrictionCategories.Add(new RestrictionCategory
                        {
                            DiscordId = src.Id, RestrictionId = m.RestrictionId, Kind = m.Kind, Page = m.Page,
                        });
                        managed.Add(src.Id);
                    }
                    else sources.Add(src.Id);
                }
                await db.SaveChangesAsync(ct);
            }
            await db.SaveChangesAsync(ct);

            await reconciler.RunAsync(todo.Select(t => t.RestrictionId).Distinct().ToList(), ct);

            var after = await rest.GetGuildChannelsAsync(ct);
            int removedSources = 0;
            foreach (var src in sources.Where(s => !managed.Contains(s) && after.Any(c => c.Id == s) && after.All(c => c.ParentId != s)))
            {
                own.ExpectDelete(src);
                await rest.DeleteChannelAsync(src, ct);
                removedSources++;
            }

            var summary = $"imported {todo.Count} channels ({todo.Count(t => t.State is ChannelState.Archived)} archived), " +
                          $"skipped {skipped.Count} unresolved, deleted {removedSources} emptied source categories";
            await audit.LogAsync(modId, "Import applied", null, summary);
            return new OpResult(true, char.ToUpperInvariant(summary[0]) + summary[1..] + ".");
        });
    }

    /// <summary>Fills LastOwnerPostUtc from history and records the owner's images (spec §11 Apply step 1).</summary>
    private async Task ScanHistoryAsync(BotDbContext db, AccountChannel ac, CancellationToken ct)
    {
        if (await client.Rest.GetChannelAsync(ac.DiscordId) is not IMessageChannel ch) return;
        try
        {
            await foreach (var m in MessageHistory.ReadAfterAsync(ch, 0, ct))
            {
                if (m.Author.Id != ac.OwnerUserId) continue;
                if (m.Timestamp.UtcDateTime > ac.LastOwnerPostUtc) ac.LastOwnerPostUtc = m.Timestamp.UtcDateTime;
                await tracker.RecordImagesAsync(db, ac, m);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogWarning(e, "History scan failed for {Channel}; using its creation time", ac.DiscordId);
        }
    }

    private static async Task<DateTime?> LastPostByAsync(IMessageChannel ch, ulong userId)
    {
        ulong? before = null;
        for (int page = 0; page < 50; page++)
        {
            var batch = (before is null
                ? await ch.GetMessagesAsync(100).FlattenAsync()
                : await ch.GetMessagesAsync(before.Value, Direction.Before, 100).FlattenAsync()).ToList();
            if (batch.Count == 0) return null;
            var hit = batch.Where(m => m.Author.Id == userId).MaxBy(m => m.Id);
            if (hit is not null) return hit.Timestamp.UtcDateTime;
            before = batch.Min(m => m.Id);
        }
        return null;
    }

    public async Task<List<ImportItem>> StagedAsync()
    {
        await using var db = await dbf.CreateDbContextAsync();
        return await db.ImportItems.AsNoTracking().ToListAsync();
    }
}
