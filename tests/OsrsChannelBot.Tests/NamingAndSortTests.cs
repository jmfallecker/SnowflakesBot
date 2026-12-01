using OsrsChannelBot.Core;
using OsrsChannelBot.Data;

namespace OsrsChannelBot.Tests;

public class NaturalComparerTests
{
    [Theory]
    [InlineData("acct2", "acct10")]
    [InlineData("acct10", "acct10b")]
    [InlineData("acct10b", "acct11")]
    [InlineData("iron-7", "iron-07")]
    [InlineData("a1", "ab")]          // digit run before text run
    [InlineData("acct", "acct1")]     // prefix first
    [InlineData("Acct2", "acct10")]   // case-insensitive
    [InlineData("x99999999999999999999999", "x100000000000000000000000")] // no overflow
    public void Orders(string smaller, string larger)
    {
        Assert.True(NaturalComparer.Instance.Compare(smaller, larger) < 0);
        Assert.True(NaturalComparer.Instance.Compare(larger, smaller) > 0);
    }

    [Fact]
    public void TiesBreakOnChannelId()
    {
        Assert.True(NaturalComparer.CompareChannels("same", 1, "same", 2) < 0);
        Assert.Equal(0, NaturalComparer.Instance.Compare("same", "SAME"));
    }
}

public class NamingTests
{
    [Theory]
    [InlineData("Skill Restricted", CategoryKind.Active, 1)]
    [InlineData("Skill Restricted (2)", CategoryKind.Active, 2)]
    [InlineData("Archive - Skill Restricted", CategoryKind.Archive, 1)]
    [InlineData("Archive - Skill Restricted (3)", CategoryKind.Archive, 3)]
    public void ParsesScheme(string name, CategoryKind kind, int page)
    {
        Assert.Equal((kind, page), Naming.Parse(name, "Skill Restricted"));
        Assert.Equal(name, Naming.Category("Skill Restricted", kind, page));
    }

    [Theory]
    [InlineData("Skill Restricted 2")]
    [InlineData("Skill Restricted (1)")]
    [InlineData("Skill Restricted (02)")]
    [InlineData("skill restricted")]
    [InlineData("Archive — Skill Restricted")]
    [InlineData("Archive - Skill Restricted 2")]
    public void RejectsNearMatches(string name) => Assert.Null(Naming.Parse(name, "Skill Restricted"));

    [Theory]
    [InlineData("Iron Man 7", "iron-man-7")]
    [InlineData("  Zezima!! ", "zezima")]
    [InlineData("a - b", "a-b")]
    [InlineData("!!!", "")]
    public void ChannelNames(string account, string expected) => Assert.Equal(expected, Naming.ChannelName(account));
}

public class PermissionTests
{
    private static readonly Permissions.Context Ctx = new(100, new HashSet<ulong> { 200 }, 999);

    [Fact]
    public void OwnerGetsAllSixPermissionsInBothStates()
    {
        var active = Permissions.ActiveChannel(Ctx, [], 5, true, []);
        var archived = Permissions.ArchivedChannel(Ctx, [], 5, []);
        foreach (var set in new[] { active, archived })
        {
            var owner = set.Single(o => o.Id == 5);
            Assert.Equal(OverwriteType.Member, owner.Type);
            Assert.Equal(Permissions.Owner, owner.Allow & Permissions.Owner);
            Assert.NotEqual(0UL, owner.Allow & (1UL << 51));
            Assert.NotEqual(0UL, owner.Allow & (1UL << 52));
        }
    }

    [Fact]
    public void ClosedDeniesPostingForEveryoneAndPostingRolesButNotMods()
    {
        var template = new List<OverwriteSpec>
        {
            new(300, OverwriteType.Role, Permissions.SendMessages, 0), // a member role that can post
            new(400, OverwriteType.Role, Permissions.ViewChannel, 0),  // can't post: untouched
        };
        var set = Permissions.ActiveChannel(Ctx, template, 5, false, []);
        Assert.Equal(Permissions.Posting, set.Single(o => o.Id == 100).Deny & Permissions.Posting);
        Assert.Equal(Permissions.Posting, set.Single(o => o.Id == 300).Deny & Permissions.Posting);
        Assert.Equal(0UL, set.Single(o => o.Id == 300).Allow & Permissions.SendMessages);
        Assert.Equal(template[1], set.Single(o => o.Id == 400));
        Assert.Equal(Permissions.Posting, set.Single(o => o.Id == 200).Allow & Permissions.Posting);
        Assert.NotEqual(0UL, set.Single(o => o.Id == 999).Allow & Permissions.SendMessages);
    }

    [Fact]
    public void OpenAddsNoExtraOverrides()
    {
        var set = Permissions.ActiveChannel(Ctx, [], 5, true, []);
        Assert.Equal([5UL, 999UL], set.Select(o => o.Id).ToArray());
    }

    [Fact]
    public void ArchivedHidesFromEveryoneShowsModsAndKeepsExtrasHidden()
    {
        var extra = new OverwriteSpec(777, OverwriteType.Member, Permissions.ViewChannel | Permissions.SendMessages, 0);
        var set = Permissions.ArchivedChannel(Ctx, [], 5, [extra]);
        Assert.Equal(Permissions.ViewChannel, set.Single(o => o.Id == 100).Deny);
        Assert.Equal(Permissions.ViewChannel, set.Single(o => o.Id == 200).Allow);
        Assert.Equal(Permissions.SendMessages, set.Single(o => o.Id == 777).Allow);
    }

    [Fact]
    public void SameSetIgnoresOrderAndEmptyOverwrites()
    {
        var a = new[] { new OverwriteSpec(1, OverwriteType.Role, 1, 0), new OverwriteSpec(2, OverwriteType.Role, 0, 0) };
        var b = new[] { new OverwriteSpec(1, OverwriteType.Role, 1, 0) };
        Assert.True(Permissions.SameSet(a, b));
    }
}
