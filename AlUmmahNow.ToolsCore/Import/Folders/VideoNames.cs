using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AlUmmahNow.ToolsCore.Import.Folders;

/// <summary>Whether a file's name and a video's name or title say the same, however they are written.</summary>
internal static partial class VideoNames
{
    /// <summary>A name as it is compared: "" when nothing of it is a letter or a digit.</summary>
    /// <remarks>Letters and digits alone, in one case and one form. Two numbers stay apart: "1 1" is not "11".</remarks>
    public static string Clean(string? name)
    {
        var text = Extension().Replace((name ?? "").Trim(), "").Normalize(NormalizationForm.FormKD).ToLowerInvariant();
        var clean = new StringBuilder(text.Length);
        var gap = false;
        foreach (var rune in text.EnumerateRunes())
        {
            // Vowel signs and hamzas, Latin accents, and the stroke that only makes a word longer
            if (rune.Value is >= 0x300 and <= 0x36F or >= 0x610 and <= 0x61A or >= 0x64B and <= 0x65F or 0x670 or >= 0x6D6 and <= 0x6ED or 0x640) continue;
            var value = rune.Value switch
            {
                0x649 or 0x6CC => 0x64A,
                0x671 => 0x627,
                0x629 => 0x647,
                0x6A9 => 0x643,
                _ => rune.Value,
            };
            var digit = Rune.IsDigit(rune);
            if (!digit && !Rune.IsLetterOrDigit(rune) && Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark))
            {
                gap = true;
                continue;
            }
            if (digit && gap && clean.Length > 0 && char.IsAsciiDigit(clean[^1])) clean.Append(' ');
            gap = false;
            if (digit) clean.Append((char)('0' + (int)Rune.GetNumericValue(rune)));
            else clean.Append(new Rune(value).ToString());
        }
        return clean.ToString();
    }

    /// <summary>The names this one may have had: as it is, and without what a download or a second copy adds at its end.</summary>
    public static IReadOnlyList<string> Forms(string? name)
    {
        var bare = Extension().Replace((name ?? "").Trim(), "");
        return new[] { Clean(name), Clean(Added().Replace(bare, "")) }.Where(f => f.Length > 0).Distinct().ToList();
    }

    /// <summary>The same name. Two that each got something else added at the end, "(1)" and "(2)", are not.</summary>
    public static bool Same(IReadOnlyList<string> one, IReadOnlyList<string> other) =>
        one.Count > 0 && other.Count > 0 && (other.Contains(one[0]) || one.Contains(other[0]));

    /// <summary>The same name, or nearly: the same numbers, and most of the letters.</summary>
    public static bool Alike(IReadOnlyList<string> one, IReadOnlyList<string> other)
    {
        if (one.Count == 0 || other.Count == 0) return false;
        if (Same(one, other)) return true;
        var (a, b) = (one[^1], other[^1]);
        if (Math.Min(a.Length, b.Length) < 8 || !Numbers().Matches(a).Select(m => m.Value).SequenceEqual(Numbers().Matches(b).Select(m => m.Value))) return false;
        if (a.Contains(b) || b.Contains(a)) return true;
        // As the site compares titles
        var threes = Threes(a).GroupBy(t => t).ToDictionary(g => g.Key, g => g.Count());
        var shared = Threes(b).GroupBy(t => t).Sum(g => Math.Min(g.Count(), threes.GetValueOrDefault(g.Key)));
        return 2.0 * shared / (a.Length + b.Length - 4) >= 0.85;
    }

    private static IEnumerable<string> Threes(string text) => Enumerable.Range(0, text.Length - 2).Select(i => text.Substring(i, 3));

    [GeneratedRegex(@"\.(mp4|mov|m4v|mkv|webm|avi|wmv|flv|mpe?g|m2?ts|ts|3gp|ogv|vob|mxf|rmvb|asf)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Extension();

    [GeneratedRegex(@"\s*(\(\d{1,3}\)|\[[A-Za-z0-9_-]{11}\]|\s-\s*copy|\scopy)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Added();

    [GeneratedRegex("[0-9]+")]
    private static partial Regex Numbers();
}
