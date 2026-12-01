namespace OsrsChannelBot.Core;

/// <summary>
/// Natural-order comparer (spec §5): lowercase, split into digit / non-digit runs, digit runs
/// by value (fewer leading zeros first on a tie), digit runs before text runs, shorter prefix first.
/// </summary>
public sealed class NaturalComparer : IComparer<string>
{
    public static readonly NaturalComparer Instance = new();

    public int Compare(string? x, string? y)
    {
        var a = (x ?? "").ToLowerInvariant();
        var b = (y ?? "").ToLowerInvariant();
        int i = 0, j = 0;
        while (i < a.Length && j < b.Length)
        {
            bool da = IsDigit(a[i]), db = IsDigit(b[j]);
            if (da != db) return da ? -1 : 1;

            int si = i, sj = j;
            while (i < a.Length && IsDigit(a[i]) == da) i++;
            while (j < b.Length && IsDigit(b[j]) == db) j++;

            var ra = a.AsSpan(si, i - si);
            var rb = b.AsSpan(sj, j - sj);
            int c = da ? CompareDigits(ra, rb) : ra.SequenceCompareTo(rb);
            if (c != 0) return c;
        }
        // One (or both) exhausted: the shorter name comes first.
        return (i < a.Length).CompareTo(j < b.Length);
    }

    /// <summary>Full ordering for channels: natural name order, then Discord ID.</summary>
    public static int CompareChannels(string nameA, ulong idA, string nameB, ulong idB)
    {
        int c = Instance.Compare(nameA, nameB);
        return c != 0 ? c : idA.CompareTo(idB);
    }

    private static bool IsDigit(char c) => c is >= '0' and <= '9';

    private static int CompareDigits(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        var ta = a.TrimStart('0');
        var tb = b.TrimStart('0');
        if (ta.Length != tb.Length) return ta.Length.CompareTo(tb.Length);
        int c = ta.SequenceCompareTo(tb);
        if (c != 0) return c;
        // Equal value: fewer leading zeros first.
        return a.Length.CompareTo(b.Length);
    }
}
