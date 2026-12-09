namespace AlUmmahNow.ToolsCore.Import;

/// <summary>
/// The languages a person chose, in the scan results, for caption files the scan could not place
/// (<see cref="ScannedVideo.UnlabelledCaptionPaths"/>).
/// </summary>
public static class CaptionChoices
{
    /// <summary>The languages a person can choose for such a file.</summary>
    public static readonly IReadOnlyList<string> Languages = new[] { "ar", "en" };

    /// <summary>
    /// Whether <paramref name="path"/> can take <paramref name="language"/>: no caption of the video has it, nor a file
    /// before it in <paramref name="chosen"/>. A file that cannot is left out, as it was before the choice.
    /// </summary>
    public static bool IsFree(ScannedVideo video, IReadOnlyList<(string Path, string? Language)> chosen, string path, string language)
    {
        if (video.Captions.Any(c => c.Language == language)) return false;
        foreach (var (other, otherLanguage) in chosen)
        {
            if (other == path) return true;
            if (otherLanguage == language) return false;
        }
        return true;
    }

    /// <summary>
    /// The video with each chosen file among its captions (no longer noted as unknown), in the order chosen; a file whose
    /// language the video already has stays out. The same video when nothing was chosen.
    /// </summary>
    public static ScannedVideo Apply(ScannedVideo video, IReadOnlyList<(string Path, string? Language)> chosen)
    {
        var added = new List<CaptionFile>();
        foreach (var (path, language) in chosen)
        {
            if (language is null || !Languages.Contains(language) || !video.UnlabelledCaptionPaths.Contains(path)) continue;
            if (!IsFree(video, chosen, path, language)) continue;
            added.Add(new CaptionFile(language, path));
        }
        if (added.Count == 0) return video;

        var paths = added.Select(c => c.Path).ToHashSet(StringComparer.Ordinal);
        var names = paths.Select(Path.GetFileName).ToHashSet(StringComparer.Ordinal);
        return video with
        {
            Captions = video.Captions.Concat(added).ToArray(),
            Notes = video.Notes.Where(n => !(n.Code == ScanNoteCode.CaptionLanguageUnknown && names.Contains(n.Detail))).ToArray(),
            UnlabelledCaptionPaths = video.UnlabelledCaptionPaths.Where(p => !paths.Contains(p)).ToArray(),
        };
    }
}
