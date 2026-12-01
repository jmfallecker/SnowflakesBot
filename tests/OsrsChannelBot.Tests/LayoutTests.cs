using OsrsChannelBot.Core;
using OsrsChannelBot.Data;

namespace OsrsChannelBot.Tests;

/// <summary>
/// An in-memory guild that applies layout plans the way Discord would, so tests can run the
/// planner repeatedly to a fixed point (as the reconciler does).
/// </summary>
internal sealed class FakeGuild
{
    private ulong _nextId = 10_000;
    public List<GuildChannel> Channels { get; } = [];
    public List<Restriction> Restrictions { get; } = [];
    public List<RestrictionCategory> Managed { get; } = [];
    public List<LayoutChannel> Accounts { get; } = [];
    public HashSet<int> Blocked { get; } = [];
    public ulong? Anchor { get; set; }
    public int PageSize { get; set; } = 50;
    public int MaxSeenInCategory { get; private set; }

    public ulong NewId() => _nextId++;

    public ulong AddCategory(string name, int? restrictionId = null, CategoryKind kind = CategoryKind.Active, int page = 1)
    {
        var id = NewId();
        int pos = Channels.Where(c => c.IsCategory).Select(c => c.Position + 1).DefaultIfEmpty(0).Max();
        Channels.Add(new GuildChannel(id, ChannelTypes.Category, name, pos, null, []));
        if (restrictionId is { } r) Managed.Add(new RestrictionCategory { DiscordId = id, RestrictionId = r, Kind = kind, Page = page });
        return id;
    }

    public ulong AddChannel(string name, ulong parent, int restrictionId, CategoryKind kind = CategoryKind.Active)
    {
        var id = NewId();
        Channels.Add(new GuildChannel(id, ChannelTypes.Text, name, 1000 + (int)(id % 1000), parent, []));
        Accounts.Add(new LayoutChannel(id, restrictionId, kind));
        return id;
    }

    public PlanInput Input => new(Channels, Restrictions, Managed, Accounts, Blocked, Anchor, PageSize);

    /// <summary>Runs plan/apply until the plan is empty, like the reconciler. Returns the rounds used.</summary>
    public int Reconcile(bool oneAtATime = false)
    {
        for (int round = 1; round <= 6; round++)
        {
            var plan = LayoutPlanner.Plan(Input);
            if (plan.IsEmpty) return round;
            Apply(plan, oneAtATime);
        }
        throw new Xunit.Sdk.XunitException("Layout did not converge");
    }

    private void Apply(LayoutPlan plan, bool oneAtATime)
    {
        foreach (var c in plan.Create)
            AddCategory(Naming.Category(Restrictions.Single(r => r.Id == c.RestrictionId).Name, c.Kind, c.Page),
                c.RestrictionId, c.Kind, c.Page);
        if (plan.Create.Count > 0) return;

        foreach (var r in plan.Renames)
        {
            Replace(r.CategoryId, c => c with { Name = r.Name });
            Managed.Single(m => m.DiscordId == r.CategoryId).Page = r.Page;
        }

        if (oneAtATime)
        {
            var counts = Channels.Where(c => c.ParentId is not null).GroupBy(c => c.ParentId!.Value).ToDictionary(g => g.Key, g => g.Count());
            var order = SafeMoveOrder.Order(counts, Channels.ToDictionary(c => c.Id, c => c.ParentId), plan.Placements,
                Managed.ToDictionary(m => m.DiscordId, m => m.Page), Managed.Select(m => m.DiscordId).ToList(), PageSize);
            foreach (var m in order)
            {
                Replace(m.ChannelId, c => c with { ParentId = m.ParentId });
                CheckCapacity();
            }
        }
        foreach (var p in plan.Placements) Replace(p.ChannelId, c => c with { ParentId = p.ParentId, Position = p.Position });
        if (!oneAtATime) CheckCapacity();

        foreach (var id in plan.Delete)
        {
            Assert.DoesNotContain(Channels, c => c.ParentId == id);
            Channels.RemoveAll(c => c.Id == id);
            Managed.RemoveAll(m => m.DiscordId == id);
        }
        foreach (var p in plan.CategoryPositions.Where(p => Channels.Any(c => c.Id == p.CategoryId)))
            Replace(p.CategoryId, c => c with { Position = p.Position });
    }

    private void CheckCapacity()
    {
        int max = Channels.Where(c => c.ParentId is not null).GroupBy(c => c.ParentId).Select(g => g.Count()).DefaultIfEmpty(0).Max();
        MaxSeenInCategory = Math.Max(MaxSeenInCategory, max);
    }

    private void Replace(ulong id, Func<GuildChannel, GuildChannel> f)
    {
        int i = Channels.FindIndex(c => c.Id == id);
        Channels[i] = f(Channels[i]);
    }

    public GuildChannel Get(ulong id) => Channels.Single(c => c.Id == id);
    public string NameOf(ulong id) => Get(id).Name;

    /// <summary>Channel names in a category, in display order.</summary>
    public List<string> In(ulong categoryId) =>
        Channels.Where(c => c.ParentId == categoryId).OrderBy(c => c.Position).ThenBy(c => c.Id).Select(c => c.Name).ToList();

    public List<ulong> Pages(int restrictionId, CategoryKind kind) =>
        Managed.Where(m => m.RestrictionId == restrictionId && m.Kind == kind).OrderBy(m => m.Page).Select(m => m.DiscordId).ToList();

    public List<string> CategoryOrder() =>
        Channels.Where(c => c.IsCategory).OrderBy(c => c.Position).ThenBy(c => c.Id).Select(c => c.Name).ToList();
}

public class LayoutTests
{
    private static FakeGuild WithRestriction(out ulong page1, string name = "B")
    {
        var g = new FakeGuild();
        g.Restrictions.Add(new Restriction { Id = 1, Name = name });
        page1 = g.AddCategory(name, 1);
        return g;
    }

    private static List<string> Expected(IEnumerable<string> names) => names.Order(NaturalComparer.Instance).ToList();

    [Fact]
    public void FiftyOneChannelsSplitFiftyPlusOneWithTheLastInNaturalOrder()
    {
        var g = WithRestriction(out var p1);
        var names = Enumerable.Range(1, 51).Select(i => $"acct{i}").Reverse().ToList();
        foreach (var n in names) g.AddChannel(n, p1, 1);

        g.Reconcile();

        var pages = g.Pages(1, CategoryKind.Active);
        Assert.Equal(2, pages.Count);
        Assert.Equal("B (2)", g.NameOf(pages[1]));
        Assert.Equal(Expected(names).Take(50), g.In(pages[0]));
        Assert.Equal(["acct51"], g.In(pages[1]));
    }

    [Fact]
    public void EarlyInsertPushesOldFiftiethAcrossBothBoundariesWithThreePages()
    {
        var g = WithRestriction(out var p1);
        var names = Enumerable.Range(10, 110).Select(i => $"acct{i}").ToList(); // 110 → 3 pages
        foreach (var n in names) g.AddChannel(n, p1, 1);
        g.Reconcile();
        var pages = g.Pages(1, CategoryKind.Active);
        Assert.Equal("acct59", g.In(pages[0])[^1]);
        Assert.Equal("acct109", g.In(pages[1])[^1]);

        g.AddChannel("acct1", pages[^1], 1); // sorts first; created in the last page
        g.Reconcile();

        Assert.Equal("acct1", g.In(pages[0])[0]);
        Assert.Equal("acct58", g.In(pages[0])[^1]);
        Assert.Equal("acct59", g.In(pages[1])[0]);
        Assert.Equal("acct109", g.In(pages[2])[0]);
        Assert.Equal(11, g.In(pages[2]).Count);
    }

    [Fact]
    public void ArchivingFromPageOnePullsBackAndDeletesTheEmptyLastPage()
    {
        var g = WithRestriction(out var p1);
        var ids = Enumerable.Range(1, 51).Select(i => g.AddChannel($"acct{i}", p1, 1)).ToList();
        g.Reconcile();
        var page2 = g.Pages(1, CategoryKind.Active)[1];

        // Archive acct1: its state changes and the reconciler moves it.
        g.Accounts[0] = g.Accounts[0] with { Kind = CategoryKind.Archive };
        g.Reconcile();

        Assert.DoesNotContain(g.Channels, c => c.Id == page2);
        var pages = g.Pages(1, CategoryKind.Active);
        Assert.Single(pages);
        Assert.Equal(50, g.In(pages[0]).Count);
        Assert.Equal("acct51", g.In(pages[0])[^1]);
        var archive = g.Pages(1, CategoryKind.Archive).Single();
        Assert.Equal("Archive - B", g.NameOf(archive));
        Assert.Equal(["acct1"], g.In(archive));
    }

    [Fact]
    public void ArchiveCategoriesPageTheSameWay()
    {
        var g = WithRestriction(out var p1);
        foreach (var i in Enumerable.Range(1, 51)) g.AddChannel($"old{i}", p1, 1, CategoryKind.Archive);
        g.Reconcile();
        var pages = g.Pages(1, CategoryKind.Archive);
        Assert.Equal(["Archive - B", "Archive - B (2)"], pages.Select(g.NameOf));
        Assert.Equal(["old51"], g.In(pages[1]));
    }

    [Fact]
    public void ReconcilingTwiceChangesNothing()
    {
        var g = WithRestriction(out var p1);
        foreach (var i in Enumerable.Range(1, 120)) g.AddChannel($"c{i}", p1, 1);
        g.Reconcile();
        Assert.True(LayoutPlanner.Plan(g.Input).IsEmpty);
    }

    [Fact]
    public void OneAtATimeFallbackNeverExceedsFifty()
    {
        var g = WithRestriction(out var p1);
        var p2 = g.AddCategory("B (2)", 1, page: 2);
        var p3 = g.AddCategory("B (3)", 1, page: 3);
        // Three full-ish pages whose names all need to rotate.
        foreach (var i in Enumerable.Range(0, 50)) g.AddChannel($"z{i:000}", p1, 1);
        foreach (var i in Enumerable.Range(0, 50)) g.AddChannel($"m{i:000}", p2, 1);
        foreach (var i in Enumerable.Range(0, 20)) g.AddChannel($"a{i:000}", p3, 1);

        g.Reconcile(oneAtATime: true);

        Assert.True(g.MaxSeenInCategory <= 50, $"saw {g.MaxSeenInCategory}");
        Assert.Equal("a000", g.In(p1)[0]);
        Assert.Equal("z049", g.In(p3)[^1]);
    }

    [Fact]
    public void UnmanagedCategoriesKeepOrderAndBlockGoesAfterAnchor()
    {
        var g = new FakeGuild();
        var u1 = g.AddCategory("Info");
        var anchor = g.AddCategory("Accounts header");
        var u3 = g.AddCategory("Voice");
        g.Restrictions.AddRange([
            new Restriction { Id = 1, Name = "Skill Restricted" }, new Restriction { Id = 2, Name = "Activity Restricted" },
            new Restriction { Id = 3, Name = "Area Restricted" }]);
        var skill = g.AddCategory("Skill Restricted", 1);
        var act = g.AddCategory("Activity Restricted", 2);
        g.AddCategory("Area Restricted", 3);
        g.AddChannel("x", skill, 1, CategoryKind.Archive);
        g.Anchor = anchor;

        g.Reconcile();

        Assert.Equal(
            ["Info", "Accounts header", "Activity Restricted", "Area Restricted", "Skill Restricted", "Archive - Skill Restricted", "Voice"],
            g.CategoryOrder());

        g.Anchor = null;
        g.Reconcile();
        Assert.Equal(["Info", "Accounts header", "Voice"], g.CategoryOrder().Take(3));
        Assert.Equal("Archive - Skill Restricted", g.CategoryOrder()[^1]);
        _ = (u1, u3, act);
    }

    [Fact]
    public void BlockedRestrictionIsNotResorted()
    {
        var g = WithRestriction(out var p1);
        var c = g.AddChannel("b", p1, 1);
        g.AddChannel("a", p1, 1);
        g.Blocked.Add(1);
        var plan = LayoutPlanner.Plan(g.Input);
        Assert.Empty(plan.Placements);
        Assert.Empty(plan.Create);
        _ = c;
    }

    [Fact]
    public void MissingMiddlePageIsRenumbered()
    {
        var g = WithRestriction(out var p1);
        var p3 = g.AddCategory("B (3)", 1, page: 3);
        g.AddChannel("a", p1, 1);
        g.AddChannel("b", p3, 1);
        g.Reconcile();
        // Two channels fit on one page: the stray page is emptied and removed.
        Assert.Single(g.Pages(1, CategoryKind.Active));
        Assert.Equal(["a", "b"], g.In(p1));
    }

    [Fact]
    public void EmptyRestrictionGetsNoNewCategoryButKeepsItsFirstPage()
    {
        var g = new FakeGuild();
        g.Restrictions.Add(new Restriction { Id = 1, Name = "Skill Restricted" });
        g.AddCategory("Skill Restricted"); // existing but not adopted yet
        Assert.True(LayoutPlanner.Plan(g.Input).IsEmpty);

        g.Restrictions.Add(new Restriction { Id = 2, Name = "B" });
        var page1 = g.AddCategory("B", 2);
        g.Reconcile();
        Assert.Contains(g.Channels, c => c.Id == page1);
    }
}
