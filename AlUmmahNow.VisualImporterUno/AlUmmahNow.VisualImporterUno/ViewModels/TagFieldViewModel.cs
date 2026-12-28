using AlUmmahNow.ToolsCore.Import;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AlUmmahNow.VisualImporterUno.ViewModels;

/// <summary>
/// A file's tags (AUN-939): the tags, what is being typed, and what is offered: tags found in this video's own words, the
/// channel's own tags and Islamic terms, and the other language's word for a tag just added. Nothing offered is added
/// without a tap, and the field works the same when the server has no suggestions to give.
/// </summary>
public sealed class TagFieldViewModel : ObservableObject, IDisposable
{
    /// <summary>Asked for after this pause in typing a tag.</summary>
    public static readonly TimeSpan SearchAfter = TimeSpan.FromMilliseconds(250);

    /// <summary>While the server is still looking, the same request goes again this often, for a minute.</summary>
    public static readonly TimeSpan VideoPoll = TimeSpan.FromSeconds(3);

    public const int VideoMaxPolls = 20;

    /// <summary>Suggestions shown at once.</summary>
    public const int MaxShown = 8;

    /// <summary>The tags of the video at once; the next follow as these are added or dismissed, as on the website.</summary>
    public const int MaxFromVideo = 10;

    /// <summary>More than are shown: the tags the item has already are left out here.</summary>
    private const int AskedFor = 50;

    private readonly ITagsApi? _api;
    private readonly string? _channelId;
    private readonly VideoTagText? _video;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly HashSet<string> _dismissed = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<TagSuggestion>> _found = new(StringComparer.Ordinal);

    private IReadOnlyList<string> _tags = Array.Empty<string>();
    private string _text = "";
    private IReadOnlyList<string> _setTags = Array.Empty<string>();
    private string _setText = "";
    private IReadOnlyList<TagSuggestion> _ofVideo = Array.Empty<TagSuggestion>();
    private IReadOnlyList<TagCounterpart> _counterparts = Array.Empty<TagCounterpart>();
    private bool _finding;
    private bool _noSuggestions;
    private bool _noCounterparts;
    private bool _shown;
    private CancellationTokenSource? _searching;
    private readonly CancellationTokenSource _open = new();

    /// <param name="api">Null: the field has no suggestions.</param>
    /// <param name="channelId">The channel whose tags are suggested; null while none is chosen, and nothing is asked then.</param>
    /// <param name="video">What the video says about itself, for "From this video"</param>
    public TagFieldViewModel(ITagsApi? api, string? channelId, VideoTagText? video, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _api = string.IsNullOrEmpty(channelId) ? null : api;
        _channelId = channelId;
        _video = video is { IsEmpty: false } ? video : null;
        _delay = delay ?? Task.Delay;
    }

    public IReadOnlyList<string> Tags => _tags;

    /// <summary>What is in the box: being typed, or a tag that can't be added as it is.</summary>
    public string Text => _text;

    /// <summary>Why what is in the box can't be added.</summary>
    public TagProblem Problem => TagRules.Add(_tags, _text).Problem;

    /// <summary>The message under the box, or null.</summary>
    public string? ProblemKey => Problem switch
    {
        TagProblem.TooLong => "Tags_TooLong",
        TagProblem.TooMany => "Tags_TooMany",
        _ => null,
    };

    /// <summary>Tags or text differ from what <see cref="Set"/> gave.</summary>
    public bool IsChanged => _text != _setText || !_tags.SequenceEqual(_setTags);

    /// <summary>Nothing typed: the channel's own tags, most used first. While typing: the ones like the text, then Islamic terms.</summary>
    public IReadOnlyList<TagSuggestion> Suggestions
    {
        get
        {
            if (IsFull) return Array.Empty<TagSuggestion>();
            var query = Query;
            var key = TagRules.Key(query);
            if (!_found.TryGetValue(key, out var found))
            {
                // Until the server answers, what is known already
                found = _found.Values.SelectMany(f => f).Where(s => TagRules.Key(s.Tag).Contains(key, StringComparison.Ordinal)).ToList();
            }

            var above = FromVideo.Select(s => s.Tag).Concat(Offers.Select(o => o.Counterpart)).Select(TagRules.Key).ToHashSet(StringComparer.Ordinal);
            return Offered(found, s => s.Tag).Where(s => (IsTyping || s.Source == "channel") && !above.Contains(TagRules.Key(s.Tag))).Take(MaxShown).ToList();
        }
    }

    /// <summary>"From this video": found in its title, description, captions and their translations, best first.</summary>
    public IReadOnlyList<TagSuggestion> FromVideo => IsFull ? Array.Empty<TagSuggestion>() : Offered(_ofVideo, s => s.Tag).Take(MaxFromVideo).ToList();

    /// <summary>More tags of this video are being looked for.</summary>
    public bool IsFinding => _finding && !IsFull;

    /// <summary>The other language's word for the tags just added, where this video does not have it already.</summary>
    public IReadOnlyList<TagCounterpart> Offers => IsFull
        ? Array.Empty<TagCounterpart>()
        : Offered(_counterparts, c => c.Counterpart).Where(c => TagRules.Has(_tags, c.Tag) && !TagRules.Has(FromVideo.Select(s => s.Tag), c.Counterpart)).ToList();

    private bool IsFull => _tags.Count >= TagRules.MaxCount;

    /// <summary>A tag is being typed: the suggestions are the ones like it.</summary>
    public bool IsTyping => Query.Length > 0;

    public string SuggestionsKey => IsTyping ? "Tags_Suggestions" : "Tags_Channel";

    /// <summary>The tag being typed, without its hash.</summary>
    private string Query => TagRules.Split(_text.Substring(TagRules.UnfinishedFrom(_text))).FirstOrDefault() is { Length: <= TagRules.MaxLength } typed ? typed : "";

    /// <summary>The tags the file or its video has. One that breaks the limits waits in the box, with the message.</summary>
    public void Set(IEnumerable<string> tags)
    {
        var fits = TagRules.Take(Array.Empty<string>(), TagRules.Clean(tags));
        _tags = _setTags = fits.Tags;
        _text = _setText = Rest(fits.Left, "");
        _counterparts = Array.Empty<TagCounterpart>();
        Raise();
    }

    /// <summary>The field is on screen: suggestions are asked for from now on.</summary>
    public void Show()
    {
        if (_shown || _open.IsCancellationRequested) return;
        _shown = true;
        Search(TimeSpan.Zero);
        if (_api is not null && _video is not null) _ = LookAsync(_api, _channelId!, _video, _open.Token);
    }

    /// <summary>The field closed: nothing more is asked.</summary>
    public void Dispose()
    {
        _open.Cancel();
        _searching?.Cancel();
    }

    // Typing

    /// <summary>
    /// The box's text after a key or a paste. A separator or the next hash adds what is before it; a paste of several tags
    /// adds them all. What can't be added stays in the box, whole, with a separator after it so that the next tag never runs
    /// into it. Making it shorter adds nothing by itself: it is still being changed.
    /// </summary>
    public void Type(string text)
    {
        if (text == _text) return;
        TakeText(text);
        // A line break ends a tag, it is never part of what waits in the box
        if (_text.AsSpan().IndexOfAny('\r', '\n') >= 0)
        {
            var from = TagRules.UnfinishedFrom(_text);
            _text = Rest(TagRules.Split(_text.Substring(0, from)), _text.Substring(from));
            Raise();
        }
    }

    private void TakeText(string text)
    {
        var pasted = Inserted(_text, text) is { Length: > 1 } piece && (TagRules.UnfinishedFrom(piece) > 0 || TagRules.Split(piece).Count > 1);
        var tail = pasted ? text.Length : TagRules.HasEnd(Inserted(_text, text)) ? TagRules.UnfinishedFrom(text) : 0;
        var head = text.Substring(0, tail);
        var written = TagRules.Split(head);
        var add = TagRules.Take(_tags, written);
        // Nothing to take out of the box: the text stays as it is typed, and the caret where it is
        if (tail == 0 || (written.Count > 0 && add.Left.Count == written.Count)) _text = text;
        else _text = Rest(add.Left, text.Substring(tail));
        _tags = add.Tags;
        AfterEdit(add.Added);
    }

    /// <summary>The Enter key: as <see cref="Commit"/>, and it ends what can't be added as a comma does.</summary>
    public bool Enter()
    {
        if (Commit()) return true;
        if (TagRules.Split(_text.Substring(TagRules.UnfinishedFrom(_text))).Count > 0)
        {
            _text = Rest(TagRules.Split(_text), "");
            AfterEdit(Array.Empty<string>());
        }

        return false;
    }

    /// <summary>
    /// Leaving the field or Save: what is typed becomes tags. False when something can't, and stays in the box with
    /// <see cref="ProblemKey"/>.
    /// </summary>
    public bool Commit()
    {
        if (_text.Length == 0) return true;
        var add = TagRules.Add(_tags, _text);
        if (add.Added.Count == 0 && add.Left.Count > 0 && add.Left.Count == TagRules.Split(_text).Count) return false;
        _tags = add.Tags;
        _text = Rest(add.Left, "");
        AfterEdit(add.Added);
        return add.Left.Count == 0;
    }

    /// <summary>For Save: as <see cref="Commit"/>, but stored tags nobody touched never stop it.</summary>
    public bool CommitForSave() => !IsChanged || Commit();

    public void Remove(string tag)
    {
        var kept = _tags.Where(t => t != tag).ToList();
        if (kept.Count == _tags.Count) return;
        _tags = kept;
        AfterEdit(Array.Empty<string>());
    }

    /// <summary>Backspace in an empty box.</summary>
    public void RemoveLast()
    {
        if (_text.Length == 0 && _tags.Count > 0) Remove(_tags[_tags.Count - 1]);
    }

    // What is offered

    /// <summary>A suggestion was picked: it takes the place of the text typed to find it.</summary>
    public void Add(TagSuggestion suggestion)
    {
        var add = TagRules.Take(_tags, new[] { suggestion.Tag });
        if (add.Added.Count == 0) return;
        // A tag waiting in the box with its message is not what was typed to find this one
        _text = Rest(TagRules.Split(Query.Length > 0 ? _text.Substring(0, TagRules.UnfinishedFrom(_text)) : _text), "");
        _tags = add.Tags;
        AfterEdit(add.Added);
    }

    /// <summary>One tap on the other language's word. Its own counterpart is on the item already, so none is asked for.</summary>
    public void Add(TagCounterpart offer) => AddRoom(new[] { offer.Counterpart }, ask: false);

    /// <summary>Every tag of this video that is shown, up to the limit.</summary>
    public void AddAllFromVideo() => AddRoom(FromVideo.Select(s => s.Tag), ask: true);

    /// <summary>Every word offered in the other language, up to the limit.</summary>
    public void AddAllOffers() => AddRoom(Offers.Select(o => o.Counterpart), ask: false);

    private void AddRoom(IEnumerable<string> tags, bool ask)
    {
        var add = TagRules.Take(_tags, tags.ToList());
        if (add.Added.Count == 0) return;
        _tags = add.Tags;
        AfterEdit(add.Added, ask);
    }

    /// <summary>Not this one: it stays away for as long as the form is open.</summary>
    public void Dismiss(string tag)
    {
        if (_dismissed.Add(TagRules.Key(tag))) Raise();
    }

    private List<T> Offered<T>(IEnumerable<T> found, Func<T, string> tag)
    {
        var out_ = _tags.Select(TagRules.Key).Concat(_dismissed).ToHashSet(StringComparer.Ordinal);
        return found.Where(f => out_.Add(TagRules.Key(tag(f)))).ToList();
    }

    private void AfterEdit(IReadOnlyList<string> added, bool ask = true)
    {
        Raise();
        if (_shown) Search(SearchAfter);
        if (ask && added.Count > 0) _ = AskCounterpartsAsync(added);
    }

    private void Raise() => OnPropertyChanged(string.Empty);

    /// <summary>The box: what could not be added, ended with a separator, then what is being typed.</summary>
    private static string Rest(IReadOnlyList<string> left, string tail)
    {
        tail = tail.TrimStart();
        return left.Count == 0 ? tail : TagRules.Join(left) + (TagRules.IsRightToLeft(tail.Length == 0 ? left[^1] : tail) ? "، " : ", ") + tail;
    }

    /// <summary>The piece that came into the text: the part the old and the new one do not share at their ends.</summary>
    private static string Inserted(string before, string after)
    {
        var start = 0;
        while (start < before.Length && start < after.Length && before[start] == after[start]) start++;
        var end = 0;
        while (end < before.Length - start && end < after.Length - start && before[before.Length - 1 - end] == after[after.Length - 1 - end]) end++;
        return after.Substring(start, after.Length - start - end);
    }

    // Asking the server. What it does not answer is not shown; the field goes on without it.

    private void Search(TimeSpan after)
    {
        var query = Query;
        _searching?.Cancel();
        if (_api == null || _noSuggestions || _found.ContainsKey(TagRules.Key(query))) return;
        var cancel = _searching = CancellationTokenSource.CreateLinkedTokenSource(_open.Token);
        _ = SearchAsync(_api, _channelId!, query, after, cancel.Token);
    }

    private async Task SearchAsync(ITagsApi api, string channel, string query, TimeSpan after, CancellationToken cancel)
    {
        try
        {
            if (after > TimeSpan.Zero) await _delay(after, cancel);
            var found = await api.TagSuggestionsAsync(channel, query, AskedFor, cancel);
            if (cancel.IsCancellationRequested) return;
            _found[TagRules.Key(query)] = found;
            Raise();
        }
        catch (Exception ex) when (IsQuiet(ex))
        {
            if (!cancel.IsCancellationRequested && IsMissing(ex)) _noSuggestions = true;
        }
    }

    private async Task LookAsync(ITagsApi api, string channel, VideoTagText video, CancellationToken cancel)
    {
        try
        {
            _finding = true;
            Raise();
            // The same request each time, so the server finds the search it began
            var tags = _tags;
            for (var polls = 0; ; polls++)
            {
                var answer = await api.VideoTagsAsync(channel, video, tags, cancel);
                if (cancel.IsCancellationRequested) return;
                _ofVideo = polls == 0 ? answer.Suggestions : After(_ofVideo, answer.Suggestions);
                if (!answer.IsPending || polls >= VideoMaxPolls) break;
                Raise();
                await _delay(VideoPoll, cancel);
            }
        }
        catch (Exception ex) when (IsQuiet(ex))
        {
            // What was found so far stays
        }
        finally
        {
            _finding = false;
            if (!cancel.IsCancellationRequested) Raise();
        }
    }

    /// <summary>Later finds go after the ones that are there: nothing moves under the pointer.</summary>
    private static IReadOnlyList<TagSuggestion> After(IReadOnlyList<TagSuggestion> shown, IReadOnlyList<TagSuggestion> found)
    {
        var known = shown.Select(s => TagRules.Key(s.Tag)).ToHashSet(StringComparer.Ordinal);
        return shown.Concat(found.Where(s => known.Add(TagRules.Key(s.Tag)))).ToList();
    }

    private async Task AskCounterpartsAsync(IReadOnlyList<string> added)
    {
        if (_api == null || _noCounterparts) return;
        var cancel = _open.Token;
        try
        {
            var found = await _api.TagCounterpartsAsync(_channelId!, added, cancel);
            if (cancel.IsCancellationRequested || found.Count == 0) return;
            _counterparts = _counterparts.Concat(found).ToList();
            Raise();
        }
        catch (Exception ex) when (IsQuiet(ex))
        {
            if (!cancel.IsCancellationRequested && IsMissing(ex)) _noCounterparts = true;
        }
    }

    private static bool IsQuiet(Exception ex) => ex is ImportApiException or OperationCanceledException;

    /// <summary>A server without this, or one that refuses it: it is not asked again.</summary>
    private static bool IsMissing(Exception ex) => ex is ImportApiException { Status: 403 or 404 or 405 };
}
