using OsrsChannelBot.Data;

namespace OsrsChannelBot.Core;

public static class ChannelTypes
{
    public const int Text = 0;
    public const int Category = 4;
}

/// <summary>A guild channel as read from Discord's REST API.</summary>
public sealed record GuildChannel(
    ulong Id, int Type, string Name, int Position, ulong? ParentId, IReadOnlyList<OverwriteSpec> Overwrites)
{
    public bool IsCategory => Type == ChannelTypes.Category;
}

public sealed record LayoutChannel(ulong Id, int RestrictionId, CategoryKind Kind);

public sealed record PlanInput(
    IReadOnlyList<GuildChannel> Guild,
    IReadOnlyList<Restriction> Restrictions,
    IReadOnlyList<RestrictionCategory> Managed,
    IReadOnlyList<LayoutChannel> Channels,
    IReadOnlySet<int> Blocked,
    ulong? AnchorCategoryId,
    int PageSize);

public sealed record PlannedCategory(int RestrictionId, CategoryKind Kind, int Page);
public sealed record ChannelPlacement(ulong ChannelId, ulong ParentId, int Position, bool ParentChanged);
public sealed record CategoryRename(ulong CategoryId, string Name, int Page);
public sealed record CategoryPosition(ulong CategoryId, int Position);

public sealed class LayoutPlan
{
    public List<PlannedCategory> Create { get; } = [];
    public List<ChannelPlacement> Placements { get; } = [];
    public List<CategoryRename> Renames { get; } = [];
    public List<ulong> Delete { get; } = [];
    public List<CategoryPosition> CategoryPositions { get; } = [];

    public bool IsEmpty => Create.Count == 0 && Placements.Count == 0 && Renames.Count == 0
                           && Delete.Count == 0 && CategoryPositions.Count == 0;
}

/// <summary>
/// Computes the target layout (spec §5) and the diff against Discord. Pure: no I/O.
/// If categories are missing, only <see cref="LayoutPlan.Create"/> is filled; the caller creates
/// them and plans again.
/// </summary>
public static class LayoutPlanner
{
    public static LayoutPlan Plan(PlanInput input)
    {
        var plan = new LayoutPlan();
        var byId = input.Guild.ToDictionary(c => c.Id);
        var restrictions = input.Restrictions
            .OrderBy(r => r.Name, NaturalComparer.Instance).ThenBy(r => r.Id).ToList();

        var groups = new List<(Restriction R, CategoryKind Kind, List<RestrictionCategory> Cats)>();
        foreach (var kind in new[] { CategoryKind.Active, CategoryKind.Archive })
        foreach (var r in restrictions)
        {
            var cats = input.Managed
                .Where(m => m.RestrictionId == r.Id && m.Kind == kind && byId.ContainsKey(m.DiscordId))
                .OrderBy(m => m.Page).ThenBy(m => byId[m.DiscordId].Position).ThenBy(m => m.DiscordId)
                .ToList();
            groups.Add((r, kind, cats));
        }

        // Pass 1: categories to create.
        foreach (var (r, kind, cats) in groups)
        {
            if (input.Blocked.Contains(r.Id)) continue;
            int needed = PagesNeeded(input, r.Id, kind);
            for (int p = cats.Count + 1; p <= needed; p++) plan.Create.Add(new PlannedCategory(r.Id, kind, p));
        }
        if (plan.Create.Count > 0) return plan;

        // Pass 2: placements, renames, deletions.
        var toDelete = new HashSet<ulong>();
        foreach (var (r, kind, cats) in groups)
        {
            if (input.Blocked.Contains(r.Id)) continue;
            var list = input.Channels
                .Where(c => c.RestrictionId == r.Id && c.Kind == kind && byId.ContainsKey(c.Id))
                .Select(c => byId[c.Id])
                .ToList();
            list.Sort((a, b) => NaturalComparer.CompareChannels(a.Name, a.Id, b.Name, b.Id));

            for (int k = 0; k < list.Count; k++)
            {
                var ch = list[k];
                var target = cats[k / input.PageSize].DiscordId;
                int pos = k % input.PageSize;
                bool parentChanged = ch.ParentId != target;
                if (parentChanged || ch.Position != pos)
                    plan.Placements.Add(new ChannelPlacement(ch.Id, target, pos, parentChanged));
            }

            // An Active restriction keeps its first category even when empty; empty archive pages go.
            int keep = Math.Max(PagesNeeded(input, r.Id, kind), kind == CategoryKind.Active ? 1 : 0);
            for (int p = 0; p < cats.Count; p++)
            {
                if (p >= keep)
                {
                    toDelete.Add(cats[p].DiscordId);
                    continue;
                }
                var name = Naming.Category(r.Name, kind, p + 1);
                if (byId[cats[p].DiscordId].Name != name || cats[p].Page != p + 1)
                    plan.Renames.Add(new CategoryRename(cats[p].DiscordId, name, p + 1));
            }
        }
        plan.Delete.AddRange(toDelete);

        // Pass 3: managed block order. Unmanaged categories keep their relative order.
        var allCats = input.Guild.Where(c => c.IsCategory).OrderBy(c => c.Position).ThenBy(c => c.Id).ToList();
        var managedIds = input.Managed.Select(m => m.DiscordId).ToHashSet();
        var block = groups.SelectMany(g => g.Cats).Select(m => m.DiscordId).Where(id => !toDelete.Contains(id))
            .Concat(toDelete).ToList();
        var unmanaged = allCats.Where(c => !managedIds.Contains(c.Id)).Select(c => c.Id).ToList();

        int anchorIdx = input.AnchorCategoryId is { } a ? unmanaged.IndexOf(a) : -1;
        var order = new List<ulong>(unmanaged);
        order.InsertRange(anchorIdx >= 0 ? anchorIdx + 1 : order.Count, block);
        // Managed categories not in any group (e.g. a removed restriction's leftovers) stay at the end.
        order.AddRange(allCats.Select(c => c.Id).Where(id => !order.Contains(id)));

        for (int i = 0; i < order.Count; i++)
            if (byId[order[i]].Position != i) plan.CategoryPositions.Add(new CategoryPosition(order[i], i));

        return plan;
    }

    private static int PagesNeeded(PlanInput input, int restrictionId, CategoryKind kind)
    {
        int n = input.Channels.Count(c => c.RestrictionId == restrictionId && c.Kind == kind);
        // A restriction with no channels gets no new category: seeded restrictions mustn't create
        // duplicates of categories that are still waiting to be adopted.
        return (n + input.PageSize - 1) / input.PageSize;
    }
}

/// <summary>
/// Orders parent changes so no category ever holds more than the page size (spec §6 step 4).
/// Moves into later pages go first, which frees each page's overflow before it is refilled.
/// </summary>
public static class SafeMoveOrder
{
    public sealed record Move(ulong ChannelId, ulong ParentId);

    /// <param name="counts">Current number of channels in each category (all channel types).</param>
    /// <param name="currentParent">Current parent of each channel being moved.</param>
    /// <param name="pageOf">Page number of each destination category; later pages are filled first.</param>
    /// <param name="spare">Categories that may be used as a temporary stop to break a cycle.</param>
    public static List<Move> Order(
        IReadOnlyDictionary<ulong, int> counts, IReadOnlyDictionary<ulong, ulong?> currentParent,
        IEnumerable<ChannelPlacement> moves, IReadOnlyDictionary<ulong, int> pageOf,
        IReadOnlyCollection<ulong> spare, int capacity)
    {
        var count = new Dictionary<ulong, int>(counts);
        var parent = new Dictionary<ulong, ulong?>(currentParent);
        var pending = moves.Where(m => m.ParentChanged)
            .OrderByDescending(m => pageOf.GetValueOrDefault(m.ParentId)).ToList();
        var result = new List<Move>();

        void Apply(ulong channel, ulong dest)
        {
            if (parent[channel] is { } src) count[src] = count.GetValueOrDefault(src) - 1;
            count[dest] = count.GetValueOrDefault(dest) + 1;
            parent[channel] = dest;
            result.Add(new Move(channel, dest));
        }

        while (pending.Count > 0)
        {
            int idx = pending.FindIndex(m => count.GetValueOrDefault(m.ParentId) < capacity);
            if (idx >= 0)
            {
                var m = pending[idx];
                pending.RemoveAt(idx);
                Apply(m.ChannelId, m.ParentId);
                continue;
            }
            // Every destination is full: park one channel somewhere with room to break the cycle.
            var stuck = pending[0];
            var stop = spare.FirstOrDefault(s => s != parent[stuck.ChannelId] && count.GetValueOrDefault(s) < capacity);
            if (stop == 0) throw new InvalidOperationException("No category has room to break a move cycle.");
            Apply(stuck.ChannelId, stop);
        }
        return result;
    }
}
