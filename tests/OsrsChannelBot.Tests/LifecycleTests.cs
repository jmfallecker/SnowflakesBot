using OsrsChannelBot.Core;
using OsrsChannelBot.Data;

namespace OsrsChannelBot.Tests;

public class LifecycleTests
{
    private static readonly BotOptions O = new();
    private static readonly DateTime T0 = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void NormalDatesCountFromLastOwnerPost()
    {
        var c = new AccountChannel { LastOwnerPostUtc = T0 };
        Assert.Equal(T0.AddDays(60), LifecycleMath.ArchiveDate(c, O));
        Assert.Equal(T0.AddDays(365), LifecycleMath.DeleteDate(c, O));
        Assert.Equal(T0.AddDays(358), LifecycleMath.ExportDate(c, O));
    }

    [Fact]
    public void LongIdleImportGetsEveryWarningBeforeAnything()
    {
        var now = T0.AddYears(3);
        var c = new AccountChannel { LastOwnerPostUtc = T0, ProtectedUntilUtc = now + O.ImportGrace };
        var archive = LifecycleMath.ArchiveDate(c, O);
        Assert.Equal(now.AddDays(30), archive);

        // Both archive warnings are still ahead.
        Assert.Null(LifecycleMath.DueWarning(archive, O.ArchiveWarnings, [], now).Send);
        Assert.Equal(TimeSpan.FromDays(14), LifecycleMath.DueWarning(archive, O.ArchiveWarnings, [], now.AddDays(16)).Send);

        // Once archived, deletion is at least the longest delete lead away.
        c.ArchivedUtc = archive;
        var delete = LifecycleMath.DeleteDate(c, O);
        Assert.Equal(archive.AddDays(30), delete);
        // On the day it's archived, only the 30-day delete warning is due.
        Assert.Equal(TimeSpan.FromDays(30), LifecycleMath.DueWarning(delete, O.DeleteWarnings, [], archive).Send);
    }

    [Fact]
    public void WarningFiresOnceAndOnlyTheMostUrgentAfterDowntime()
    {
        var target = T0.AddDays(60);
        var (send, mark) = LifecycleMath.DueWarning(target, O.ArchiveWarnings, [], target.AddDays(-2));
        Assert.Equal(TimeSpan.FromDays(3), send);
        Assert.Equal([TimeSpan.FromDays(3), TimeSpan.FromDays(14)], mark);

        var again = LifecycleMath.DueWarning(target, O.ArchiveWarnings, mark, target.AddDays(-1));
        Assert.Null(again.Send);
    }

    [Fact]
    public void ExemptionsRespectDates()
    {
        var c = new AccountChannel { ExemptUntilUtc = T0.AddDays(5) };
        Assert.True(LifecycleMath.IsExempt(c, T0));
        Assert.False(LifecycleMath.IsExempt(c, T0.AddDays(5)));
        Assert.True(LifecycleMath.IsExempt(new AccountChannel { ExemptIndefinitely = true }, T0));
    }

    [Theory]
    [InlineData(79, null)]
    [InlineData(80, 0.80)]
    [InlineData(96, 0.95)]
    [InlineData(100, 1.0)]
    public void StorageThresholds(long used, double? expected) =>
        Assert.Equal(expected, LifecycleMath.StorageThreshold(used, 100, O.StorageWarnAt));
}
