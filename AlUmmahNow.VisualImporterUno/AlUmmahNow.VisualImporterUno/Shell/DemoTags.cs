using System.Text.Json;
using System.Text.Json.Nodes;
using AlUmmahNow.ToolsCore.Import;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>The demo server's tags, for frames: a small glossary, the channel's own tags, and what a video's titles have in them.</summary>
internal static class DemoTags
{
    private static readonly (string En, string Ar)[] Glossary =
    {
        ("Fiqh", "فقه"), ("Fasting", "صيام"), ("Ramadan", "رمضان"), ("Night prayer", "قيام الليل"), ("Laylat al-Qadr", "ليلة القدر"), ("Zakat", "زكاة"),
        ("Intention", "النية"), ("Eid", "العيد"), ("Hadith", "حديث"), ("Fajr prayer", "صلاة الفجر"), ("Good character", "الأخلاق"), ("Tafsir", "تفسير"),
    };

    private static readonly string[] Channel = { "Fiqh of Fasting", "دروس الشيخ", "Q&A", "أسئلة وأجوبة" };

    public static bool Answers(string path) =>
        path.EndsWith("/tag-suggestions", StringComparison.Ordinal) || path.EndsWith("/tag-counterparts", StringComparison.Ordinal) || path.StartsWith("/api/content/videos/", StringComparison.Ordinal);

    public static string Answer(string path, string query, HttpMethod method, string body)
    {
        var sent = body.Length > 0 ? JsonNode.Parse(body) : null;
        var tags = (sent?["tags"] as JsonArray ?? []).Select(t => (string?)t ?? "").ToArray();
        object result;
        if (path.EndsWith("/tag-counterparts", StringComparison.Ordinal)) result = new { counterparts = Counterparts(tags) };
        else if (!path.EndsWith("/tag-suggestions", StringComparison.Ordinal)) result = new { tags = method == HttpMethod.Get ? DemoImport.Tags : tags };
        else if (method == HttpMethod.Post) result = new { status = "ready", suggestions = OfVideo(sent, tags) };
        else
        {
            var typed = TagRules.Key(System.Web.HttpUtility.ParseQueryString(query)["q"] ?? "");
            result = new
            {
                suggestions = Channel.Select(t => Suggestion(t, "channel")).Concat(Words().Select(t => Suggestion(t, "glossary")))
                    .Where(s => TagRules.Key(s.tag).Contains(typed, StringComparison.Ordinal)).Take(20),
            };
        }
        return JsonSerializer.Serialize(new { success = true, result });
    }

    private static IEnumerable<string> Words() => Glossary.SelectMany(g => new[] { g.En, g.Ar });

    private sealed record Offered(string tag, string language, string source);

    private static Offered Suggestion(string tag, string source) => new(tag, TagRules.IsRightToLeft(tag) ? "ar" : "en", source);

    private static IEnumerable<Offered> OfVideo(JsonNode? sent, string[] tags)
    {
        var title = TagRules.Key((string?)sent?["title"]?["en"] + " " + (string?)sent?["title"]?["ar"]);
        var found = Words().Where(w => title.Contains(TagRules.Key(w), StringComparison.Ordinal)).Select(w => Suggestion(w, "title"));
        // A video on the site has captions too
        if (sent?["videoId"] is not null) found = found.Concat(new[] { Suggestion("Ramadan", "translation"), Suggestion("رمضان", "transcript") });
        return found.Where(s => !TagRules.Has(tags, s.tag));
    }

    private static IEnumerable<object> Counterparts(string[] tags)
    {
        foreach (var tag in tags)
        {
            var key = TagRules.Key(tag);
            foreach (var (en, ar) in Glossary)
            {
                if (TagRules.Key(en) == key) yield return new { tag, language = "en", counterpart = ar, counterpartLanguage = "ar" };
                else if (TagRules.Key(ar) == key) yield return new { tag, language = "ar", counterpart = en, counterpartLanguage = "en" };
            }
        }
    }
}
