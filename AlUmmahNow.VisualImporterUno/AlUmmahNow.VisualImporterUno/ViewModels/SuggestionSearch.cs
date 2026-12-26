using AlUmmahNow.VisualImporterUno.Shell;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;

namespace AlUmmahNow.VisualImporterUno.ViewModels;

/// <summary>A row of a box's list: something to choose, or (no choice) a word about the search.</summary>
public abstract record Suggestion(object? Choice, string Title, string? Detail)
{
    /// <summary>As it is drawn: a list is a popup (see <see cref="Loc.PopupLine"/>).</summary>
    public string Shown => Choice is null ? Loc.PopupLine(Title) : Title;

    public Visibility DetailShown => string.IsNullOrEmpty(Detail) ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>What a screen reader says, as it is read.</summary>
    public virtual string Spoken => Title;

    public sealed override string ToString() => Spoken;
}

/// <summary>What <see cref="SuggestionBoxes"/> needs of a search, whatever it looks up.</summary>
public interface ISuggestionSearch
{
    bool HasRows { get; }
    bool Answers(string text);
    Task SearchAsync(string query);
    void Cancel();
}

/// <summary>
/// Looks things up for a box that suggests them (<see cref="ChannelSearch"/>, <see cref="OwnerSearch"/>). The rows are replaced in one step and, once a search
/// has started, are never empty on the way to the next ones: emptied and filled in one go, Uno's AutoSuggestBox closes its list
/// and opens it again, and the first close's Closed event, which arrives later, closes it for good (the owner's report 2026-11-25).
/// </summary>
public abstract partial class SuggestionSearch<T, TRow> : ObservableObject, ISuggestionSearch, IDisposable where TRow : Suggestion
{
    private readonly Func<string, CancellationToken, Task<IReadOnlyList<T>>> _find;
    private readonly Func<T, TRow> _row;
    private readonly Func<string, TRow> _word;
    private readonly Func<string, string> _none;
    private readonly TimeSpan _pause;
    private readonly Action<Exception?> _ended;
    private CancellationTokenSource? _search;
    private IReadOnlyList<TRow>? _before;

    /// <param name="row">The row of something found</param>
    /// <param name="word">A row that only says something about the search</param>
    /// <param name="none">That row's words when nothing is found for a text</param>
    /// <param name="pause">How long typing rests before the server is asked</param>
    /// <param name="ended">A search has ended, with what went wrong; not called for one that was cancelled</param>
    protected SuggestionSearch(Func<string, CancellationToken, Task<IReadOnlyList<T>>> find, Func<T, TRow> row, Func<string, TRow> word, Func<string, string> none, TimeSpan pause, Action<Exception?> ended) =>
        (_find, _row, _word, _none, _pause, _ended) = (find, row, word, none, pause, ended);

    [ObservableProperty]
    private IReadOnlyList<TRow> _rows = [];

    public bool HasRows => Rows.Count > 0;

    /// <summary>What was last found.</summary>
    public IReadOnlyList<T> Found { get; private set; } = [];

    /// <summary>The text it was found for; null: it was not found by a search</summary>
    private string? _foundFor;

    /// <summary>What was last found is this text's.</summary>
    public bool Answers(string text) => _foundFor == text && Found.Count > 0;

    /// <summary>Shows these; a search that has not answered yet is given up.</summary>
    public void Show(IReadOnlyList<T> found)
    {
        _search?.Cancel();
        Put(found, null);
    }

    private void Put(IReadOnlyList<T> found, string? foundFor)
    {
        _before = null;
        _foundFor = foundFor;
        Found = found;
        Rows = found.Select(_row).ToArray();
    }

    /// <summary>Looks it up a moment after typing stops. The rows stay until the answer is there.</summary>
    public async Task SearchAsync(string query)
    {
        _search?.Cancel();
        using var search = new CancellationTokenSource();
        _search = search;
        if (Found.Count == 0 && _before is null)
        {
            _before = Rows;
            Rows = [_word(Loc.Get("Channel_Searching"))];
        }
        try
        {
            await Task.Delay(_pause, search.Token);
            var found = await _find(query, search.Token);
            if (search.IsCancellationRequested) return;
            if (found.Count > 0)
            {
                Put(found, query);
            }
            else
            {
                _before = null;
                _foundFor = query;
                Found = [];
                Rows = [_word(_none(query))];
            }
            _ended(null);
        }
        catch (OperationCanceledException) when (search.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (search.IsCancellationRequested) return;
            Back();
            _ended(ex);
        }
        finally
        {
            if (_search == search) _search = null;
        }
    }

    /// <summary>No answer is wanted any more: something was chosen, or the list was closed.</summary>
    public void Cancel()
    {
        _search?.Cancel();
        Back();
    }

    /// <summary>Without "Searching…".</summary>
    private void Back()
    {
        if (_before is not { } before) return;
        _before = null;
        Rows = before;
    }

    public void Dispose() => _search?.Cancel();
}
