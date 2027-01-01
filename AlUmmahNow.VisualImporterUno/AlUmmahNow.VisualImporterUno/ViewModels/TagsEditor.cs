using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.VisualImporterUno.Shell;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AlUmmahNow.VisualImporterUno.ViewModels;

/// <summary>
/// One file's tags in their dialog: a file found by the scan, one in the queue, or one whose video is on the site already,
/// which shows the tags it has there and saves to it.
/// </summary>
public sealed partial class TagsEditor : ObservableObject, IDisposable
{
    private readonly Func<CancellationToken, Task<IReadOnlyList<string>>>? _load;
    private readonly Func<IReadOnlyList<string>, CancellationToken, Task> _save;
    private readonly CancellationTokenSource _closed = new();

    /// <param name="load">The tags on the site; null when <paramref name="tags"/> are the ones to show</param>
    internal TagsEditor(string title, TagFieldViewModel field, IReadOnlyList<string> tags,
        Func<CancellationToken, Task<IReadOnlyList<string>>>? load, Func<IReadOnlyList<string>, CancellationToken, Task> save)
    {
        Title = title;
        Field = field;
        _load = load;
        _save = save;
        if (load is null)
        {
            field.Set(tags);
            _isReady = true;
        }
    }

    public string Title { get; }
    public TagFieldViewModel Field { get; }

    /// <summary>The tags are here and can be changed.</summary>
    [ObservableProperty] private bool _isReady;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _error = "";

    /// <summary>The tags on the site could not be read: they can be asked for again.</summary>
    [ObservableProperty] private bool _canLoadAgain;

    public async Task LoadAsync()
    {
        if (_load is null || IsReady || IsBusy) return;
        (IsBusy, Error, CanLoadAgain) = (true, "", false);
        try
        {
            var tags = await _load(_closed.Token);
            if (_closed.IsCancellationRequested) return;
            Field.Set(tags);
            IsReady = true;
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested) { }
        catch (ImportApiException ex)
        {
            Error = Reason("Tags_LoadFailed", ex);
            CanLoadAgain = ex.IsRetryable;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <returns>False: the dialog stays, with what is wrong at the field or in <see cref="Error"/></returns>
    public async Task<bool> SaveAsync()
    {
        if (!IsReady || IsBusy || !Field.CommitForSave()) return false;
        if (!Field.IsChanged) return true;
        (IsBusy, Error) = (true, "");
        try
        {
            await _save(Field.Tags, _closed.Token);
            return true;
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested)
        {
            return false;
        }
        catch (ImportApiException ex)
        {
            Error = Reason("Tags_SaveFailed", ex);
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static string Reason(string key, ImportApiException ex) =>
        ex.Status == 404 ? Loc.Get("Tags_VideoGone") : Loc.WithDetail(Loc.Get(key), ex.Status >= 500 ? BulkImportViewModel.ErrorText("videos_unreachable", null) : BulkImportViewModel.ErrorText(ex));

    public void Dispose()
    {
        _closed.Cancel();
        Field.Dispose();
    }
}

public sealed partial class BulkImportViewModel
{
    /// <summary>The tags of a file the scan found, as it will go to the queue.</summary>
    internal TagsEditor EditTags(ReviewRow row) => new(row.Title,
        new TagFieldViewModel(_workspace.Api, SelectedChannel?.Id, VideoTagText.Of(row.VideoShown)), row.Tags, null,
        (tags, _) =>
        {
            row.EditedTags = tags;
            return Task.CompletedTask;
        });
}

public sealed partial class QueueViewModel
{
    /// <summary>The tags of a file in the queue: its video's own once there is one.</summary>
    internal TagsEditor? EditTags(QueueRow row) =>
        _workspace.Queue.Find(row.Id) is { Video: not null } item ? QueuedTags(item, row.Title, _workspace.Queue, _workspace.Api) : null;

    internal static TagsEditor QueuedTags(QueueItem item, string title, ImportQueue queue, ImportApiClient api)
    {
        var field = new TagFieldViewModel(api, item.ChannelId, VideoTagText.Of(item.Video, item.VideoId));
        return new TagsEditor(title, field, item.Video.Metadata.Tags,
            item.VideoId is { } onSite ? ct => api.GetVideoTagsAsync(onSite, ct) : null,
            async (tags, ct) =>
            {
                // Its video may have been made while the dialog was open
                var videoId = item.VideoId;
                if (videoId is not null) await api.UpdateVideoTagsAsync(videoId, tags, ct);
                queue.SetTags(item.Id, tags, sent: videoId is not null);
            });
    }
}

public sealed partial class ReviewRow
{
    /// <summary>The tags chosen in the row's dialog; null: the ones its files have.</summary>
    internal IReadOnlyList<string>? EditedTags
    {
        get => _editedTags;
        set
        {
            _editedTags = value;
            OnPropertyChanged(nameof(TagsLabel));
            OnPropertyChanged(nameof(TagsName));
        }
    }

    private IReadOnlyList<string>? _editedTags;

    internal IReadOnlyList<string> Tags => EditedTags ?? Video.Metadata.Tags;

    private ScannedVideo WithTags(ScannedVideo video) =>
        EditedTags is { } tags ? video with { Metadata = video.Metadata with { Tags = tags } } : video;

    public string TagsLabel => TagsText.Label(Tags);
    public string TagsName => TagsText.Name(Tags, Title);
}

public sealed partial class QueueRow
{
    [ObservableProperty] private string _tagsLabel = "";
    [ObservableProperty] private string _tagsName = "";
    [ObservableProperty] private bool _hasTags;

    private void ShowTags(QueueItem item)
    {
        HasTags = item is { Video: not null, ChannelId.Length: > 0 } && item.Phase != ItemPhase.NoVideo;
        // A video that was on the channel before has its own tags, not the file's
        var tags = item.AlreadyImported && item.TagsSent == 0 ? null : item.Video?.Metadata.Tags;
        TagsLabel = TagsText.Label(tags);
        TagsName = TagsText.Name(tags, Title);
    }
}

/// <summary>What the link to a file's tags says.</summary>
internal static class TagsText
{
    /// <param name="tags">Null: not known here</param>
    public static string Label(IReadOnlyList<string>? tags) => tags is null ? Loc.Get("Tags_Title") : Loc.Plural("Tags_Count", TagRules.Fit(tags).Tags.Count);

    /// <summary>What a screen reader calls it: the title too, as every row has one.</summary>
    public static string Name(IReadOnlyList<string>? tags, string title) => Label(tags) + (Loc.IsArabic ? "، " : ", ") + title;
}

/// <summary>What the tag field's chips say.</summary>
internal static class TagFieldText
{
    /// <summary>The language named beside an offered word: "صلاة · Arabic".</summary>
    public static string Language(TagCounterpart offer) => LanguageName(offer) is { } name ? (Loc.IsArabic ? "" : "· ") + name : "";

    /// <summary>A suggestion's tooltip: the whole tag, and where it comes from under it.</summary>
    public static string About(TagSuggestion suggestion) => Loc.WithDetail(suggestion.Tag, Source(suggestion));

    public static string About(TagCounterpart offer) => Loc.WithDetail(offer.Counterpart, LanguageName(offer));

    /// <summary>What a screen reader calls the button that adds it.</summary>
    public static string AddName(TagSuggestion suggestion) => Joined(Loc.Format("Tags_Add", suggestion.Tag), Source(suggestion));

    public static string AddName(TagCounterpart offer) => Joined(Loc.Format("Tags_Add", offer.Counterpart), LanguageName(offer));

    /// <summary>What a screen reader hears after tags were added.</summary>
    public static string Added(IEnumerable<string> tags) => Loc.Format("Tags_Added", string.Join(Loc.IsArabic ? "، " : ", ", tags));

    /// <summary>"From the title" and the like; null for a source this app does not know.</summary>
    public static string? Source(TagSuggestion suggestion) => suggestion.Source is "title" or "description" or "transcript" or "translation" or "channel" or "glossary"
        ? Loc.Get("Tags_From_" + suggestion.Source)
        : null;

    private static string? LanguageName(TagCounterpart offer)
    {
        var code = offer.Language ?? (TagRules.IsRightToLeft(offer.Counterpart) ? "ar" : "en");
        return code is "ar" or "en" ? BulkImportViewModel.LanguageName(code) : null;
    }

    private static string Joined(string what, string? more) => more is null ? what : what + (Loc.IsArabic ? "، " : ", ") + more;
}
