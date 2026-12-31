using AlUmmahNow.ToolsCore;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>What stands behind a page and is kept while other pages are open.</summary>
internal interface IKeptPage
{
    /// <summary>The page opens again: what other pages can have changed is read anew.</summary>
    void ComeBack();

    /// <summary>The app's language changed, and this one's texts are in the new one: it takes over what was chosen in <paramref name="before"/>.</summary>
    void TakeChoices(object before);
}

/// <summary>
/// The chosen channel and everything else picked or typed on the pages. Each visit makes a new page, so what was chosen on it is
/// kept here until it is opened again. It belongs to one person in one environment of one brand (<see cref="ImportWorkspace"/> has
/// it): nothing of it is left once they sign out or another account is there.
/// </summary>
internal sealed class KeptPages : IDisposable
{
    private readonly ToolsSession _session;
    private readonly Func<string> _language;
    private readonly object _gate = new();
    private readonly Dictionary<Type, (object Page, string Language)> _pages = new();
    private readonly Dictionary<Type, double> _places = new();
    private string? _account;

    public KeptPages(ToolsSession session, Func<string> language)
    {
        (_session, _language) = (session, language);
        _session.Changed += OnSessionChanged;
    }

    private void OnSessionChanged(object? sender, EventArgs e) => Forget(unless: _session.Account?.UserId);

    /// <summary>The page's own from its last visit, or a new one.</summary>
    public T Get<T>(Func<T> make) where T : class, IKeptPage
    {
        // Nobody is signed in: nothing to keep it for
        if (_session.Account?.UserId is not { } account) return make();
        Forget(unless: account);
        (object Page, string Language) kept;
        lock (_gate) kept = _pages.GetValueOrDefault(typeof(T));
        var language = _language();
        if (kept.Page is T page && kept.Language == language)
        {
            page.ComeBack();
            return page;
        }
        var made = make();
        if (kept.Page is not null) made.TakeChoices(kept.Page);
        lock (_gate)
        {
            // Signed out meanwhile
            if (_session.Account?.UserId == account) (_account, _pages[typeof(T)]) = (account, (made, language));
        }
        return made;
    }

    /// <summary>How far down a page was scrolled, or 0.</summary>
    public double PlaceOf(Type page)
    {
        lock (_gate) return _places.GetValueOrDefault(page);
    }

    public void SetPlace(Type page, double offset)
    {
        lock (_gate) if (_session.Account is not null) _places[page] = offset;
    }

    private void Forget(string? unless)
    {
        lock (_gate)
        {
            if (unless is not null && (_account ?? unless) == unless) return;
            _pages.Clear();
            _places.Clear();
            _account = null;
        }
    }

    public void Dispose()
    {
        _session.Changed -= OnSessionChanged;
        Forget(unless: null);
    }
}
