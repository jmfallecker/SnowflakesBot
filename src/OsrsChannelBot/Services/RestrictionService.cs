using Microsoft.EntityFrameworkCore;
using OsrsChannelBot.Core;
using OsrsChannelBot.Data;
using OsrsChannelBot.DiscordApi;

namespace OsrsChannelBot.Services;

/// <summary>/restriction commands (spec §3 Managed categories, §10).</summary>
public sealed class RestrictionService(
    IDbContextFactory<BotDbContext> dbf, StructuralQueue queue, Reconciler reconciler, DiscordRest rest,
    ImportService imports, OwnEvents own, Audit audit)
{
    public async Task SeedAsync()
    {
        await using var db = await dbf.CreateDbContextAsync();
        if (await db.Restrictions.AnyAsync()) return;
        db.Restrictions.AddRange(BotOptions.DefaultRestrictions.Select(n => new Restriction { Name = n }));
        await db.SaveChangesAsync();
    }

    public async Task<List<Restriction>> ListAsync()
    {
        await using var db = await dbf.CreateDbContextAsync();
        return (await db.Restrictions.AsNoTracking().ToListAsync()).OrderBy(r => r.Name, NaturalComparer.Instance).ToList();
    }

    public async Task<Restriction?> FindAsync(string name) =>
        (await ListAsync()).FirstOrDefault(r => r.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>/restriction add name: a new restriction and its first category.</summary>
    public Task<OpResult> AddAsync(string name, ulong modId) =>
        queue.EnqueueAsync("restriction add", async ct =>
        {
            name = name.Trim();
            if (name.Length == 0 || name.Length > 80) return OpResult.Fail("Give a name of 1–80 characters.");
            await using var db = await dbf.CreateDbContextAsync(ct);
            if ((await db.Restrictions.ToListAsync(ct)).Any(r => r.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                return OpResult.Fail("A restriction with that name already exists.");
            var r = new Restriction { Name = name };
            db.Restrictions.Add(r);
            await db.SaveChangesAsync(ct);
            await reconciler.CreateCategoryAsync(db, await rest.GetGuildChannelsAsync(ct), r, CategoryKind.Active, 1, ct);
            await reconciler.RunAsync([r.Id], ct);
            await audit.LogAsync(modId, "Restriction added", null, name);
            return new OpResult(true, $"Added **{name}**.");
        });

    /// <summary>
    /// /restriction add category: adopts the category and every existing derivative with exactly
    /// the scheme's names, then stages their channels for import.
    /// </summary>
    public async Task<OpResult> AdoptAsync(ulong categoryId, ulong modId)
    {
        var result = await queue.EnqueueAsync("restriction adopt", async ct =>
        {
            var snap = await rest.GetGuildChannelsAsync(ct);
            var cat = snap.FirstOrDefault(c => c.Id == categoryId && c.IsCategory);
            if (cat is null) return (OpResult.Fail("That category doesn't exist."), 0, new List<ulong>());
            await using var db = await dbf.CreateDbContextAsync(ct);
            var managed = (await db.RestrictionCategories.Select(c => c.DiscordId).ToListAsync(ct)).ToHashSet();
            if (managed.Contains(categoryId)) return (OpResult.Fail("That category is already managed."), 0, new List<ulong>());

            var name = cat.Name;
            var r = (await db.Restrictions.ToListAsync(ct)).FirstOrDefault(x => x.Name == name);
            if (r is not null && await db.RestrictionCategories.AnyAsync(c => c.RestrictionId == r.Id, ct))
                return (OpResult.Fail($"**{name}** already has managed categories."), 0, new List<ulong>());
            if (r is null)
            {
                r = new Restriction { Name = name };
                db.Restrictions.Add(r);
                await db.SaveChangesAsync(ct);
            }

            var adopted = new List<ulong>();
            foreach (var c in snap.Where(c => c.IsCategory && !managed.Contains(c.Id)))
            {
                var m = c.Id == categoryId ? (CategoryKind.Active, 1) : Naming.Parse(c.Name, name);
                if (m is null || (c.Id != categoryId && m.Value == (CategoryKind.Active, 1))) continue;
                db.RestrictionCategories.Add(new RestrictionCategory
                {
                    DiscordId = c.Id, RestrictionId = r.Id, Kind = m.Value.Item1, Page = m.Value.Item2,
                });
                adopted.Add(c.Id);
            }
            db.LookalikeAlerts.RemoveRange(db.LookalikeAlerts.Where(a => adopted.Contains(a.CategoryId)));
            await db.SaveChangesAsync(ct);
            return (new OpResult(true, ""), r.Id, adopted);
        });

        var (op, restrictionId, cats) = result;
        if (!op.Ok) return op;
        foreach (var c in cats) await imports.StageCategoryAsync(c, restrictionId, modId);
        await audit.LogAsync(modId, "Restriction adopted", null,
            $"{cats.Count} categories adopted; their channels are staged for import");
        return new OpResult(true, $"Adopted {cats.Count} categories. Their channels are staged; check `/import review` and finish with `/import apply`.");
    }

    /// <summary>Removes a restriction and its categories. Refused while it has channels.</summary>
    public Task<OpResult> RemoveAsync(int restrictionId, ulong modId) =>
        queue.EnqueueAsync("restriction remove", async ct =>
        {
            await using var db = await dbf.CreateDbContextAsync(ct);
            var r = await db.Restrictions.FindAsync([restrictionId], ct);
            if (r is null) return OpResult.Fail("Unknown restriction.");
            if (await db.AccountChannels.AnyAsync(c => c.RestrictionId == r.Id && c.State != ChannelState.Deleted, ct)
                || await db.ImportItems.AnyAsync(i => i.RestrictionId == r.Id, ct))
                return OpResult.Fail($"**{r.Name}** still has channels. Move or merge them first.");
            var snap = await rest.GetGuildChannelsAsync(ct);
            var cats = await db.RestrictionCategories.Where(c => c.RestrictionId == r.Id).ToListAsync(ct);
            if (cats.Any(c => snap.Any(s => s.ParentId == c.DiscordId)))
                return OpResult.Fail($"A **{r.Name}** category still holds untracked channels. Move them out first.");
            await DeleteCategoriesAsync(db, cats, ct);
            db.Restrictions.Remove(r);
            await db.SaveChangesAsync(ct);
            await audit.LogAsync(modId, "Restriction removed", null, r.Name);
            return new OpResult(true, $"Removed **{r.Name}**.");
        });

    public Task<OpResult> RenameAsync(int restrictionId, string name, ulong modId) =>
        queue.EnqueueAsync("restriction rename", async ct =>
        {
            name = name.Trim();
            await using var db = await dbf.CreateDbContextAsync(ct);
            var r = await db.Restrictions.FindAsync([restrictionId], ct);
            if (r is null) return OpResult.Fail("Unknown restriction.");
            if ((await db.Restrictions.ToListAsync(ct)).Any(x => x.Id != r.Id && x.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                return OpResult.Fail("A restriction with that name already exists.");
            var old = r.Name;
            r.Name = name;
            await db.SaveChangesAsync(ct);
            await reconciler.RunAsync([r.Id], ct);
            await audit.LogAsync(modId, "Restriction renamed", null, $"{old} → {name}");
            return new OpResult(true, $"Renamed **{old}** to **{name}**.");
        });

    public Task<OpResult> MergeAsync(int fromId, int intoId, ulong modId) =>
        queue.EnqueueAsync("restriction merge", async ct =>
        {
            if (fromId == intoId) return OpResult.Fail("Pick two different restrictions.");
            await using var db = await dbf.CreateDbContextAsync(ct);
            var from = await db.Restrictions.FindAsync([fromId], ct);
            var into = await db.Restrictions.FindAsync([intoId], ct);
            if (from is null || into is null) return OpResult.Fail("Unknown restriction.");
            if (await db.ImportItems.AnyAsync(i => i.RestrictionId == fromId || i.RestrictionId == intoId, ct))
                return OpResult.Fail("Finish or cancel the staged import for these restrictions first.");

            var moved = await db.AccountChannels.Where(c => c.RestrictionId == fromId).ToListAsync(ct);
            foreach (var c in moved) c.RestrictionId = intoId;
            await db.SaveChangesAsync(ct);
            await reconciler.RunAsync([intoId, fromId], ct);

            var cats = await db.RestrictionCategories.Where(c => c.RestrictionId == fromId).ToListAsync(ct);
            await DeleteCategoriesAsync(db, cats, ct);
            db.Restrictions.Remove(from);
            await db.SaveChangesAsync(ct);
            await reconciler.RunAsync([intoId], ct);
            await audit.LogAsync(modId, "Restrictions merged", null, $"{from.Name} → {into.Name} ({moved.Count(c => c.State is not ChannelState.Deleted)} channels)");
            return new OpResult(true, $"Merged **{from.Name}** into **{into.Name}**.");
        });

    private async Task DeleteCategoriesAsync(BotDbContext db, List<RestrictionCategory> cats, CancellationToken ct)
    {
        foreach (var c in cats)
        {
            own.ExpectDelete(c.DiscordId);
            await rest.DeleteChannelAsync(c.DiscordId, ct);
            db.RestrictionCategories.Remove(c);
        }
        await db.SaveChangesAsync(ct);
    }
}
