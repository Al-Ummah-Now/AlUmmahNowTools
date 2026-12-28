using System.Globalization;
using System.Text.Json.Nodes;

namespace AlUmmahNow.ToolsCore.Import;

/// <summary>What the tag field asks admin-api (AUN-939). Without an answer the field works the same and offers nothing.</summary>
public interface ITagsApi
{
    /// <summary>The channel's own tags, most used first, then the glossary's words.</summary>
    Task<IReadOnlyList<TagSuggestion>> TagSuggestionsAsync(string channelId, string query, int limit, CancellationToken ct = default);

    /// <summary>Tags found in one video's own words, best first.</summary>
    Task<VideoTags> VideoTagsAsync(string channelId, VideoTagText video, IReadOnlyList<string> tags, CancellationToken ct = default);

    /// <summary>Each tag in the other language, where there is one.</summary>
    Task<IReadOnlyList<TagCounterpart>> TagCounterpartsAsync(string channelId, IReadOnlyList<string> tags, CancellationToken ct = default);
}

/// <summary>A tag offered, never added without a tap.</summary>
/// <param name="Source"><c>channel</c>, <c>glossary</c>, <c>title</c>, <c>description</c>, <c>transcript</c> or <c>translation</c></param>
public sealed record TagSuggestion(string Tag, string? Language, string? Source);

/// <summary>The tags found in a video, and whether the server is still looking (ask the same again).</summary>
public sealed record VideoTags(IReadOnlyList<TagSuggestion> Suggestions, bool IsPending);

/// <summary>One tag in the other language.</summary>
/// <param name="Language">The counterpart's language</param>
public sealed record TagCounterpart(string Tag, string Counterpart, string? Language);

/// <summary>What a video says about itself. The server adds its captions when it has the id.</summary>
/// <param name="VideoId">Null before the video exists</param>
public sealed record VideoTagText(string? VideoId, string TitleEn, string TitleAr, string DescriptionEn, string DescriptionAr)
{
    /// <summary>A file as it goes up. A name such as "video 12" says nothing about the video.</summary>
    public static VideoTagText Of(ScannedVideo video, string? videoId = null)
    {
        var m = video.Metadata;
        var (en, ar) = video.HasPlaceholderTitle ? (null, null)
            : m.TitleEn is null && m.TitleAr is null ? ImportMetadata.ByLanguage(m.Title, m.Language)
            : (m.TitleEn, m.TitleAr);
        return new VideoTagText(videoId, en?.Trim() ?? "", ar?.Trim() ?? "", m.DescriptionEn?.Trim() ?? "", m.DescriptionAr?.Trim() ?? "");
    }

    /// <summary>There is nothing to find tags in.</summary>
    public bool IsEmpty => string.IsNullOrEmpty(VideoId) && TitleEn.Length + TitleAr.Length + DescriptionEn.Length + DescriptionAr.Length == 0;

    internal Dictionary<string, object> ToBody(IReadOnlyList<string> tags)
    {
        var body = new Dictionary<string, object>();
        if (!string.IsNullOrEmpty(VideoId)) body["videoId"] = VideoId;
        if (Pair(TitleEn, TitleAr) is { } title) body["title"] = title;
        if (Pair(DescriptionEn, DescriptionAr) is { } description) body["description"] = description;
        if (tags.Count > 0) body["tags"] = tags;
        return body;
    }

    private static Dictionary<string, string>? Pair(string en, string ar)
    {
        var pair = new Dictionary<string, string>();
        if (ar.Length > 0) pair["ar"] = ar;
        if (en.Length > 0) pair["en"] = en;
        return pair.Count == 0 ? null : pair;
    }
}

public partial class ImportApiClient : ITagsApi
{
    private static string TagsPath(string channelId, string what) => $"/api/admin/import/channels/{SafePathSegment(channelId, nameof(channelId))}/{what}";

    public virtual async Task<IReadOnlyList<TagSuggestion>> TagSuggestionsAsync(string channelId, string query, int limit, CancellationToken ct = default)
    {
        var path = TagsPath(channelId, "tag-suggestions") + "?limit=" + limit.ToString(CultureInfo.InvariantCulture) + (query.Length > 0 ? "&q=" + Uri.EscapeDataString(query) : "");
        return Suggestions(await SendAsync(HttpMethod.Get, path, null, ct).ConfigureAwait(false));
    }

    public virtual async Task<VideoTags> VideoTagsAsync(string channelId, VideoTagText video, IReadOnlyList<string> tags, CancellationToken ct = default)
    {
        var result = await SendAsync(HttpMethod.Post, TagsPath(channelId, "tag-suggestions"), video.ToBody(tags), ct).ConfigureAwait(false);
        return new VideoTags(Suggestions(result), TextOf(result, "status") == "pending");
    }

    public virtual async Task<IReadOnlyList<TagCounterpart>> TagCounterpartsAsync(string channelId, IReadOnlyList<string> tags, CancellationToken ct = default)
    {
        var result = await SendAsync(HttpMethod.Post, TagsPath(channelId, "tag-counterparts"), new { tags }, ct).ConfigureAwait(false);
        return Items(result, "counterparts")
            .Select(c => new TagCounterpart(TagRules.Trim(TextOf(c, "tag")), TagRules.Trim(TextOf(c, "counterpart")), TextOf(c, "counterpartLanguage")))
            .Where(c => c.Tag.Length > 0 && IsTag(c.Counterpart)).ToList();
    }

    /// <summary>The tags a video has on the site.</summary>
    public virtual async Task<IReadOnlyList<string>> GetVideoTagsAsync(string videoId, CancellationToken ct = default)
    {
        var result = await SendAsync(HttpMethod.Get, $"/api/content/videos/{SafePathSegment(videoId, nameof(videoId))}", null, ct).ConfigureAwait(false);
        return TagRules.Clean(((result as JsonObject)?["tags"] as JsonArray ?? []).Select(t => t is JsonValue v && v.TryGetValue<string>(out var tag) ? tag : null));
    }

    /// <summary>These tags in place of the ones the video has.</summary>
    public virtual Task UpdateVideoTagsAsync(string videoId, IReadOnlyList<string> tags, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Patch, $"/api/content/videos/{SafePathSegment(videoId, nameof(videoId))}", new { tags }, ct);

    private static IReadOnlyList<TagSuggestion> Suggestions(JsonNode? result) => Items(result, "suggestions")
        .Select(s => new TagSuggestion(TagRules.Trim(TextOf(s, "tag")), TextOf(s, "language"), TextOf(s, "source")))
        .Where(s => IsTag(s.Tag)).ToList();

    private static IEnumerable<JsonNode?> Items(JsonNode? of, string name) => (of as JsonObject)?[name] as JsonArray ?? [];

    private static bool IsTag(string tag) => tag.Length > 0 && tag.Length <= TagRules.MaxLength;
}
