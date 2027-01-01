using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using AlUmmahNow.ToolsCore.Import.Sources;

namespace AlUmmahNow.ToolsCore.Import;

public sealed record TitleSuggestion(string Ar, string En);
public sealed record ExistingPlaceholderTitle(string ItemId, string VideoId, string? Title, string? Snapshot);

/// <summary>Why a pair of titles can't be used (<see cref="CaptionTitles.ProblemOf"/>).</summary>
public enum TitleProblem { None, Missing, Placeholder, VideoWord, LatinLetters, Signs, Language }

public static partial class CaptionTitles
{
    public const int MaxTitle = 160;
    public const int MaxExcerpt = 3000;

    // Keep these rules and the JSON fixtures in sync with shared-types/src/title-suggestion.ts.
    [GeneratedRegex(@"^(?:untitled|بدون عنوان|(?:youtube[ _-]+)?video|(?:video[ _#-]*|(?:img|vid|mov)[ _-]+)?[0-9٠-٩۰-۹]+(?:[ _.:/T-]+[0-9٠-٩۰-۹]+)*Z?)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Generic();
    [GeneratedRegex(@"^(?:(?:youtube|video)[ _#:-]+){1,2}#?[A-Za-z0-9_-]{11}\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LabelledId();
    [GeneratedRegex(@"^[A-Za-z0-9_-]{11}\z")]
    private static partial Regex BareId();
    [GeneratedRegex(@"^[A-Z]?[a-z]{2,}(?:(?:[-_][A-Z]?[a-z]{2,})+|[0-9]{1,4})\z")]
    private static partial Regex WordlikeId();
    [GeneratedRegex(@"[0-9_-]|[a-z].*[A-Z]|[A-Z].*[A-Z].*[a-z]")]
    private static partial Regex IdStructure();

    public static bool IsPlaceholder(string? value)
    {
        var title = value?.Trim() ?? "";
        var id = title.StartsWith('#') ? title[1..] : title;
        return Generic().IsMatch(title) || LabelledId().IsMatch(title)
            || (BareId().IsMatch(id) && (id != title || (!WordlikeId().IsMatch(id) && IdStructure().IsMatch(id))));
    }

    public static bool IsPlaceholder(ImportMetadata metadata) =>
        IsPlaceholder(metadata.Title)
        && (string.IsNullOrWhiteSpace(metadata.TitleEn) || IsPlaceholder(metadata.TitleEn))
        && (string.IsNullOrWhiteSpace(metadata.TitleAr) || IsPlaceholder(metadata.TitleAr));

    public static bool CanAccept(TitleSuggestion? suggestion) =>
        suggestion is { } pair && ValidTitle(pair.Ar) && ValidTitle(pair.En)
        && ArabicLetter().IsMatch(pair.Ar) && !AnyLatinLetter().IsMatch(pair.Ar)
        && !pair.Ar.Contains("فيديو", StringComparison.Ordinal) && LatinLetter().IsMatch(pair.En);

    /// <summary>The first reason why <see cref="CanAccept"/> refuses these two, in the order a person can act on them.</summary>
    public static TitleProblem ProblemOf(string? ar, string? en)
    {
        if (string.IsNullOrWhiteSpace(ar) || string.IsNullOrWhiteSpace(en)) return TitleProblem.Missing;
        if (CanAccept(new(ar, en))) return TitleProblem.None;
        if (IsPlaceholder(ar) || IsPlaceholder(en)) return TitleProblem.Placeholder;
        if (InvalidTitle().IsMatch(ar.Trim()) || InvalidTitle().IsMatch(en.Trim())) return TitleProblem.Signs;
        if (!ArabicLetter().IsMatch(ar) || !LatinLetter().IsMatch(en)) return TitleProblem.Language;
        if (ar.Contains("فيديو", StringComparison.Ordinal)) return TitleProblem.VideoWord;
        return AnyLatinLetter().IsMatch(ar) ? TitleProblem.LatinLetters : TitleProblem.Language;
    }

    /// <summary>
    /// Titles a person typed: one language is enough, and none of them may be only a number or a video's ID. Each has letters of its
    /// own language, so that it is not in the other one's field.
    /// </summary>
    public static bool CanType(string? ar, string? en)
    {
        var (arabic, english) = (!string.IsNullOrWhiteSpace(ar), !string.IsNullOrWhiteSpace(en));
        return (arabic || english) && (!arabic || ValidTitle(ar!) && ArabicLetter().IsMatch(ar!)) && (!english || ValidTitle(en!) && LatinLetter().IsMatch(en!));
    }

    /// <summary>The video under the titles a person gave it; one that got a real title from its files since keeps that.</summary>
    public static ScannedVideo ApplyTyped(ScannedVideo video, string? ar, string? en)
    {
        static string? Text(string? title) => string.IsNullOrWhiteSpace(title) ? null : title.Trim();
        return IsPlaceholder(video.Metadata) && CanType(ar, en)
            ? video with { Metadata = video.Metadata with { TitleAr = Text(ar), TitleEn = Text(en), ArabicTitleFirst = false } }
            : video;
    }

    private static bool ValidTitle(string title)
    {
        var trimmed = title.Trim();
        return trimmed.Length is > 0 and <= MaxTitle && !IsPlaceholder(trimmed) && !InvalidTitle().IsMatch(trimmed);
    }

    [GeneratedRegex(@"[\p{C}\p{Zl}\p{Zp}{}⟦⟧﴿﴾<>]")]
    private static partial Regex InvalidTitle();
    [GeneratedRegex(@"[A-Za-z]")]
    private static partial Regex LatinLetter();
    [GeneratedRegex(@"[A-Za-z\u00C0-\u024F\u1E00-\u1EFF]")]
    private static partial Regex AnyLatinLetter();
    [GeneratedRegex(@"[\u0620-\u063F\u0641-\u064A\u066E-\u06D3]")]
    private static partial Regex ArabicLetter();

    public static ScannedVideo Apply(ScannedVideo video, TitleSuggestion? suggestion) =>
        IsPlaceholder(video.Metadata) && CanAccept(suggestion)
            ? video with { Metadata = video.Metadata with { TitleAr = suggestion!.Ar.Trim(), TitleEn = suggestion.En.Trim(), ArabicTitleFirst = false } }
            : video;

    public static async Task<string> FileHashAsync(ScannedVideo video, SourceAccess source, CancellationToken ct)
    {
        await using var stream = source.Open(video.Path, video.Size, video.LastModifiedMs, null);
        var hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }

    public static async Task<string> ReadExcerptAsync(ScannedVideo video, SourceAccess source, CancellationToken ct)
    {
        foreach (var path in video.Captions.OrderBy(c => LanguageRank(c.Language)).Select(c => c.Path).Concat(video.UnlabelledCaptionPaths))
        {
            try
            {
                var (text, _) = await CaptionText.ReadAsync(source, path, null, ct).ConfigureAwait(false);
                var excerpt = Excerpt(text);
                if (excerpt.Length > 0) return excerpt;
            }
            catch (FormatException) { continue; }
        }
        return "";
    }

    private static int LanguageRank(string language) => language.Split('-')[0].ToLowerInvariant() switch
    {
        "ar" => 0, "en" => 1, _ => 2,
    };

    [GeneratedRegex(@"^(?<start>(?:\d+:)?\d{1,2}:\d{2}[.,]\d{3})(?:\s+-->\s+|,)\s*(?:\d+:)?\d{1,2}:\d{2}[.,]\d{3}(?:\s|$)", RegexOptions.Multiline)]
    private static partial Regex Timing();
    [GeneratedRegex(@"<[^>]*>|\{[^{}]*\}|⟦[^⟧]*⟧")]
    private static partial Regex CueMarkup();
    [GeneratedRegex(@"\s+")]
    private static partial Regex WhiteSpace();

    public static string Excerpt(string captions)
    {
        var cues = new List<(double Start, string Text)>();
        foreach (var block in Regex.Split(captions.ReplaceLineEndings("\n"), @"\n[ \t]*\n+"))
        {
            var heading = block.TrimStart('\uFEFF', ' ', '\n', '\t').Split('\n', 2)[0];
            if (heading.StartsWith("NOTE", StringComparison.Ordinal) || heading is "STYLE" or "REGION") continue;
            var match = Timing().Match(block);
            if (!match.Success) continue;
            var startParts = match.Groups["start"].Value.Replace(',', '.').Split(':');
            if (!double.TryParse(startParts[^1], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds)) continue;
            var start = seconds + int.Parse(startParts[^2], CultureInfo.InvariantCulture) * 60;
            if (startParts.Length == 3 && int.TryParse(startParts[0], out var hours)) start += hours * 3600.0;
            var line = block.IndexOf('\n', match.Index);
            if (line < 0) continue;
            var text = WhiteSpace().Replace(CueMarkup().Replace(WebUtility.HtmlDecode(block[(line + 1)..]), " "), " ").Trim();
            if (text.Length > 0) cues.Add((start, text));
        }
        var ordered = cues.OrderBy(cue => cue.Start).ToArray();
        if (ordered.Length == 0) return "";
        var opening = ordered[0].Start;
        var openingEnd = opening + 120;
        var end = ordered[^1].Start;
        double[] starts = end <= openingEnd ? [opening] : [opening, .. Enumerable.Range(1, 4).Select(i => openingEnd + (end - openingEnd) * i / 4)];
        var excerpts = new List<string>();
        for (var i = 0; i < starts.Length; i++)
        {
            var start = starts[i];
            var first = Array.FindIndex(ordered, cue => cue.Start >= start);
            if (first < 0) continue;
            var stop = i == 0 ? openingEnd : Math.Min(Math.Max(start, ordered[first].Start) + 45, i + 1 < starts.Length ? starts[i + 1] : double.PositiveInfinity);
            var limit = starts.Length == 1 ? MaxExcerpt : i == 0 ? 1396 : 400;
            var excerpt = new System.Text.StringBuilder();
            string? last = null;
            for (var n = first; n < ordered.Length; n++)
            {
                var cue = ordered[n];
                if (cue.Start > stop || (i > 0 && i < starts.Length - 1 && cue.Start == stop)) break;
                if (cue.Text == last) continue;
                last = cue.Text;
                if (excerpt.Length > 0) excerpt.Append(' ');
                excerpt.Append(cue.Text.AsSpan(0, Math.Min(cue.Text.Length, limit - excerpt.Length)));
                if (excerpt.Length >= limit) break;
            }
            if (excerpt.Length > 0 && char.IsHighSurrogate(excerpt[^1])) excerpt.Length--;
            if (excerpt.Length > 0) excerpts.Add(excerpt.ToString().TrimEnd());
        }
        return string.Join("\n", excerpts);
    }
}
