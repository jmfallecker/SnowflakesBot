using System.Globalization;
using System.Text;
using OsrsChannelBot.Data;

namespace OsrsChannelBot.Core;

public readonly record struct CategoryNameMatch(int RestrictionId, CategoryKind Kind, int Page);

public static class Naming
{
    private const string ArchivePrefix = "Archive - ";

    /// <summary>Category name for a page: "N", "N (2)", "Archive - N", "Archive - N (2)".</summary>
    public static string Category(string restriction, CategoryKind kind, int page)
    {
        var name = kind is CategoryKind.Archive ? ArchivePrefix + restriction : restriction;
        return page > 1 ? $"{name} ({page})" : name;
    }

    /// <summary>Exact match against the naming scheme of one restriction; null if it doesn't fit.</summary>
    public static (CategoryKind Kind, int Page)? Parse(string categoryName, string restriction)
    {
        if (categoryName.StartsWith(ArchivePrefix, StringComparison.Ordinal))
        {
            var page = ParsePage(categoryName[ArchivePrefix.Length..], restriction);
            if (page is not null) return (CategoryKind.Archive, page.Value);
        }
        var active = ParsePage(categoryName, restriction);
        return active is null ? null : (CategoryKind.Active, active.Value);
    }

    public static CategoryNameMatch? Match(string categoryName, IEnumerable<Restriction> restrictions)
    {
        foreach (var r in restrictions)
        {
            var m = Parse(categoryName, r.Name);
            if (m is not null) return new CategoryNameMatch(r.Id, m.Value.Kind, m.Value.Page);
        }
        return null;
    }

    private static int? ParsePage(string rest, string restriction)
    {
        if (rest == restriction) return 1;
        var prefix = restriction + " (";
        if (!rest.StartsWith(prefix, StringComparison.Ordinal) || !rest.EndsWith(')')) return null;
        var digits = rest[prefix.Length..^1];
        if (digits.Length == 0 || !digits.All(char.IsAsciiDigit)) return null;
        if (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return null;
        // "(02)" isn't the scheme; only the canonical spelling with n ≥ 2 is.
        return n >= 2 && n.ToString(CultureInfo.InvariantCulture) == digits ? n : null;
    }

    /// <summary>
    /// Normalizes an account name to a Discord text-channel name: lowercase, whitespace to '-',
    /// only letters, digits, '-' and '_', no repeated or edge hyphens, at most 100 chars.
    /// </summary>
    public static string ChannelName(string account)
    {
        var sb = new StringBuilder();
        foreach (var ch in account.Trim().ToLowerInvariant())
        {
            if (char.IsWhiteSpace(ch) || ch == '-') sb.Append('-');
            else if (char.IsLetterOrDigit(ch) || ch == '_') sb.Append(ch);
        }
        var s = sb.ToString();
        while (s.Contains("--")) s = s.Replace("--", "-");
        s = s.Trim('-');
        return s.Length > 100 ? s[..100].TrimEnd('-') : s;
    }
}
