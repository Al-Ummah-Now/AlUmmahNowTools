using System.Globalization;
using System.Text.Json;

namespace AlUmmahNow.ToolsCore.Import;

/// <summary>The fields the importer uses from a yt-dlp <c>name.info.json</c> file.</summary>
internal sealed record YtDlpInfo(ImportMetadata Metadata, string? Chapters)
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
    };

    public static YtDlpInfo Read(string path)
    {
        using var stream = File.OpenRead(path);
        Info info;
        try
        {
            // Deserialize only these fields so large arrays such as formats are skipped.
            info = JsonSerializer.Deserialize<Info>(stream, Options)
                ?? throw new FormatException("The metadata file is not a JSON object");
        }
        catch (JsonException ex)
        {
            throw new FormatException(ex.Message, ex);
        }

        var metadata = new ImportMetadata
        {
            TitleEn = ImportMetadata.Text(info.Title),
            DescriptionEn = ImportMetadata.Text(info.Description),
            Tags = (info.Tags ?? []).Select(ImportMetadata.Text).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            Language = ImportMetadata.LanguageCode(info.Language),
            PublishAt = DateOnly.TryParseExact(info.UploadDate, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "T00:00:00.000Z"
                : null,
        };

        var chapters = new List<string>();
        foreach (var chapter in info.Chapters ?? [])
        {
            if (chapter?.StartTime is { } start && start >= 0 && start < TimeSpan.MaxValue.TotalSeconds
                && ImportMetadata.Text(chapter.Title) is { } title)
                chapters.Add($"{ChapterFile.Stamp(start)} {title}");
        }

        return new YtDlpInfo(metadata, chapters.Count == 0 ? null : string.Join('\n', chapters));
    }

    private sealed class Info
    {
        public string? Title { get; init; }
        public string? Description { get; init; }
        public string?[]? Tags { get; init; }
        public string? Language { get; init; }
        public string? UploadDate { get; init; }
        public Chapter?[]? Chapters { get; init; }
    }

    private sealed class Chapter
    {
        public double? StartTime { get; init; }
        public string? Title { get; init; }
    }
}
