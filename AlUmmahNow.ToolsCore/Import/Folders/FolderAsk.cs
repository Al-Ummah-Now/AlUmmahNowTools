namespace AlUmmahNow.ToolsCore.Import.Folders;

/// <summary>What is missing of a video of a channel folder, for a person to say (wiki TOOLS-FOLDERS).</summary>
/// <remarks>
/// Kept beside the file's state, never as a state of its own: an older version of the app leaves these out and goes on. A missing
/// title holds the video back; caption files whose language is not clear wait alone, and the video goes up without them.
/// </remarks>
public sealed record FolderAsk
{
    /// <summary>Its title is only a number, a date or a video's ID: it does not go up before that is answered</summary>
    public bool Title { get; init; }
    /// <summary>Caption files whose language nothing tells</summary>
    public IReadOnlyList<CaptionMark>? Captions { get; init; }
    /// <summary>The languages of its other captions</summary>
    public IReadOnlyList<string>? Languages { get; init; }
    /// <summary>What was next to the video then (<see cref="FolderFile.SideSeen"/>): once that is another, it is looked at again</summary>
    public string? Seen { get; init; }

    internal FolderAsk? OrNone => Title || Captions is { Count: > 0 } ? this : null;
}

/// <summary>A caption file as it was when its language was asked for.</summary>
/// <param name="Name">What comes after the video's own name (<c>.srt</c>, <c>-draft.vtt</c>), so it stays the same when both are renamed</param>
public sealed record CaptionMark(string Name, long Size, long ModifiedMs)
{
    /// <summary>The caption file's name next to <paramref name="video"/>.</summary>
    public string FileOf(string video) => Name.StartsWith('/') ? Name[1..] : Path.GetFileNameWithoutExtension(video) + Name;

    internal static string NameOf(string video, string caption)
    {
        var (stem, name) = (Path.GetFileNameWithoutExtension(video), Path.GetFileName(caption));
        return name.StartsWith(stem, StringComparison.OrdinalIgnoreCase) ? name[stem.Length..] : "/" + name;
    }
}

/// <param name="Language">ar or en; null: it is left out</param>
public sealed record CaptionAnswer(CaptionMark File, string? Language)
{
    /// <summary>It went with the video, or after it. False while the video is up without it: it is added to the video then</summary>
    public bool Sent { get; init; }
}

/// <summary>What a person said about one video. It counts only for the file as it was: another file in its place is asked about again.</summary>
public sealed record FolderAnswer
{
    /// <summary>Upload it under the title it has</summary>
    public bool AsItIs { get; init; }
    public string? TitleAr { get; init; }
    public string? TitleEn { get; init; }
    /// <summary>Null: the ones its files have</summary>
    public IReadOnlyList<string>? Tags { get; init; }
    public IReadOnlyList<CaptionAnswer>? Captions { get; init; }
    /// <summary>The file it was given for; null: whatever is there. Not kept: what is kept is forgotten with the file.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public (long Size, long ModifiedMs)? For { get; init; }

    internal bool HasTitle => AsItIs || CaptionTitles.CanType(TitleAr, TitleEn);

    internal FolderAnswer With(FolderAnswer now) => new()
    {
        AsItIs = now.HasTitle ? now.AsItIs : AsItIs,
        TitleAr = now.HasTitle ? now.TitleAr : TitleAr,
        TitleEn = now.HasTitle ? now.TitleEn : TitleEn,
        Tags = now.Tags ?? Tags,
        Captions = now.Captions is not { Count: > 0 } said ? Captions : (Captions ?? []).Where(c => said.All(s => s.File.Name != c.File.Name)).Concat(said).ToList(),
    };
}

/// <summary>The title that was suggested for a file, or why none could be: it is paid for once, also across a restart.</summary>
/// <param name="Of">What was next to the video then, its captions among it</param>
public sealed record FolderSuggestion(string Of, string? Ar, string? En, string? Refused = null);
