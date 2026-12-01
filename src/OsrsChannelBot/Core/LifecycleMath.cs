using OsrsChannelBot.Data;

namespace OsrsChannelBot.Core;

/// <summary>Date math for the lifecycle job (spec §9, §11 protection). Pure.</summary>
public static class LifecycleMath
{
    public static bool IsExempt(AccountChannel c, DateTime now) =>
        c.ExemptIndefinitely || (c.ExemptUntilUtc is { } until && now < until);

    public static DateTime ArchiveDate(AccountChannel c, BotOptions o) =>
        Max(c.LastOwnerPostUtc + o.ArchiveAfter, c.ProtectedUntilUtc);

    /// <summary>
    /// Delete date: the later of the normal date and ProtectedUntilUtc, and never sooner than the
    /// longest delete lead after archiving. Without that floor a long-idle import would be archived
    /// and deleted on the same day, skipping the delete warnings and the transcript window that
    /// spec §11 promises it.
    /// </summary>
    public static DateTime DeleteDate(AccountChannel c, BotOptions o)
    {
        var archived = c.ArchivedUtc ?? ArchiveDate(c, o);
        var floor = archived + MaxDeleteLead(o);
        return Max(Max(c.LastOwnerPostUtc + o.DeleteAfter, c.ProtectedUntilUtc), floor);
    }

    public static DateTime ExportDate(AccountChannel c, BotOptions o) => DeleteDate(c, o) - o.TranscriptPreviewLead;

    public static TimeSpan MaxDeleteLead(BotOptions o) =>
        o.DeleteWarnings.Append(o.TranscriptPreviewLead).Max();

    /// <summary>
    /// Warnings due before <paramref name="target"/> that haven't been sent this idle period.
    /// Returns the most urgent one to send (smallest lead) and every due lead to record as sent,
    /// so a bot that was down past several thresholds sends one message (spec §9 Warnings).
    /// </summary>
    public static (TimeSpan? Send, List<TimeSpan> MarkSent) DueWarning(
        DateTime target, IEnumerable<TimeSpan> leads, IEnumerable<TimeSpan> alreadySent, DateTime now)
    {
        var sent = alreadySent.ToHashSet();
        var due = leads.Where(l => now >= target - l && !sent.Contains(l)).OrderBy(l => l).ToList();
        return (due.Count > 0 ? due[0] : null, due);
    }

    /// <summary>Highest storage threshold (including 100%) crossed, or null.</summary>
    public static double? StorageThreshold(long used, long limit, IEnumerable<double> warnAt)
    {
        if (limit <= 0) return 1.0;
        double ratio = (double)used / limit;
        return warnAt.Append(1.0).Where(t => ratio >= t).Cast<double?>().Max();
    }

    private static DateTime Max(DateTime a, DateTime? b) => b is { } v && v > a ? v : a;
}
