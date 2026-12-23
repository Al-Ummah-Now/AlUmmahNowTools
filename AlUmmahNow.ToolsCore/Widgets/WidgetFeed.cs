namespace AlUmmahNow.ToolsCore.Widgets;

public enum WidgetOutcome
{
    Ok,
    /// <summary>401: the token was refused</summary>
    SignedOut,
    /// <summary>The account must set up a passkey in the admin first</summary>
    NeedsPasskey,
    NotStaff,
    /// <summary>404: this server does not have the summary yet</summary>
    NotThere,
    Offline,
    Failed,
}

public sealed record WidgetAnswer(WidgetOutcome Outcome, WidgetSummary? Summary = null)
{
    public TimeSpan? RetryAfter { get; init; }
}

/// <summary>What stands between the widgets and fresh figures.</summary>
public enum WidgetProblem
{
    None,
    SignedOut,
    NeedsPasskey,
    NotStaff,
    NotThere,
    Offline,
    Failed,
}

/// <summary>
/// What every widget draws from. <see cref="Summary"/> with a <see cref="Problem"/> is the last good answer, taken at
/// <see cref="At"/>; without a summary and without a problem the first answer is on its way.
/// </summary>
public sealed record WidgetSnapshot(WidgetSummary? Summary, DateTimeOffset? At, WidgetProblem Problem, bool Refreshing)
{
    public static readonly WidgetSnapshot Loading = new(null, null, WidgetProblem.None, true);
}

/// <summary>
/// One fetch for all the widgets. It asks for the parts whose widgets are on, each when its time has come: at the chosen pace
/// (<see cref="Pace"/>), but never sooner than the server reads that part again, so asking often costs little where nothing
/// changes. It asks soon after the computer wakes (a due time that passed while it slept is due at once), and less and less
/// often while the server does not answer. The figures of an account are dropped the moment it signs out or another
/// environment opens; nothing is written to disk or to the log.
/// </summary>
public sealed class WidgetFeed : IDisposable
{
    /// <summary>What a preview, and a refusal that asking again does not change, waits</summary>
    public static readonly TimeSpan Usual = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan Pulse = TimeSpan.FromSeconds(15);
    /// <summary>A second Refresh this soon after a good answer has nothing new to bring</summary>
    private static readonly TimeSpan Settled = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan[] Waits = [TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(8), Usual];

    /// <summary>One part of the answer, as far as it was asked for.</summary>
    private sealed class Part(WidgetAsk ask)
    {
        public WidgetAsk Ask = ask;
        /// <summary>When its figures were fetched; null asks as soon as possible</summary>
        public DateTimeOffset? Fetched;
        /// <summary>The server could not read it: when to ask again, and how often it was so in a row</summary>
        public DateTimeOffset? Retry;
        public int Failures;
        public TimeSpan Keep;
        /// <summary>Keeps many computers from asking in the same second</summary>
        public double Spread;
    }

    private readonly TimeProvider _clock;
    private readonly Func<double> _jitter;
    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _closed = new();
    private readonly Dictionary<WidgetKind, Part> _parts = [];
    private ToolsSession? _session;
    private string? _account;
    /// <summary>One more with every sign-in, sign-out and environment: an answer asked for under another one is dropped</summary>
    private int _signIn;
    private WidgetSnapshot _current = WidgetSnapshot.Loading;
    private WidgetPace _pace = WidgetBoard.DefaultPace;
    /// <summary>Nothing is asked before this: the server did not answer</summary>
    private DateTimeOffset _hold;
    private int _failures;
    private bool _busy;
    private ITimer? _timer;

    /// <param name="jitter">0 to 1; keeps many computers from asking in the same second</param>
    /// <param name="log">States only, never figures or tokens</param>
    public WidgetFeed(TimeProvider? clock = null, Func<double>? jitter = null, Action<string>? log = null)
    {
        _clock = clock ?? TimeProvider.System;
        _jitter = jitter ?? Random.Shared.NextDouble;
        _log = log;
        _hold = _clock.GetUtcNow();
    }

    /// <summary>Raised on any thread</summary>
    public event EventHandler? Changed;

    public WidgetSnapshot Current { get { lock (_gate) return _current; } }

    /// <summary>When the next fetch is due; <see cref="DateTimeOffset.MaxValue"/> while only a person asks</summary>
    public DateTimeOffset Due { get { lock (_gate) return NextDue(); } }

    public bool Running { get { lock (_gate) return _timer is not null; } }

    public static TimeSpan? Between(WidgetPace pace) => pace switch
    {
        // A little under a minute, so that every fourth look at the clock finds it due
        WidgetPace.NearRealTime => TimeSpan.FromSeconds(55),
        WidgetPace.FiveMinutes => TimeSpan.FromMinutes(5),
        WidgetPace.ThirtyMinutes => TimeSpan.FromMinutes(30),
        WidgetPace.Hour => TimeSpan.FromHours(1),
        WidgetPace.Manual => null,
        _ => TimeSpan.FromMinutes(15),
    };

    /// <summary>How often. It applies at once: figures older than the new pace allows are due now.</summary>
    public WidgetPace Pace
    {
        get { lock (_gate) return _pace; }
        set
        {
            lock (_gate)
            {
                if (_pace == value) return;
                _pace = value;
            }
            if (Running) _ = TickAsync();
        }
    }

    /// <summary>The parts to keep up to date. One that is new, or for another period, is due at once.</summary>
    public void Want(IReadOnlyCollection<WidgetAsk> asks)
    {
        lock (_gate)
        {
            foreach (var gone in _parts.Keys.Where(k => asks.All(a => a.Kind != k)).ToList()) _parts.Remove(gone);
            var changed = false;
            foreach (var ask in asks)
            {
                if (_parts.TryGetValue(ask.Kind, out var part))
                {
                    if (part.Ask == ask) continue;
                    // Another period is another question; leaving the preview for the desktop is not
                    if (part.Ask.Days != ask.Days) part.Fetched = null;
                    part.Ask = ask;
                }
                else _parts[ask.Kind] = new Part(ask);
                changed = true;
            }
            if (!changed) return;
        }
        if (Running) _ = TickAsync();
    }

    private DateTimeOffset NextDue()
    {
        if (_parts.Count == 0) return DateTimeOffset.MaxValue;
        var first = _parts.Values.Min(PartDue);
        return first > _hold ? first : _hold;
    }

    private DateTimeOffset PartDue(Part part)
    {
        if (part.Retry is { } retry) return retry;
        if (part.Fetched is not { } fetched) return DateTimeOffset.MinValue;
        if (Between(_pace) is not { } pace) return DateTimeOffset.MaxValue;
        if (part.Ask.Preview && pace < Usual) pace = Usual;
        var wait = pace > part.Keep ? pace : part.Keep;
        // Near real time is worth nothing late, and at that pace the clock's own unevenness spreads the computers
        return fetched + (_pace == WidgetPace.NearRealTime ? wait : wait + wait * 0.1 * part.Spread);
    }

    /// <summary>The sign-in to read with. Another one (another environment) starts empty.</summary>
    public void Use(ToolsSession session)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_session, session)) return;
            if (_session is { } old) old.Changed -= SessionChanged;
            _session = session;
            session.Changed += SessionChanged;
            _account = null;
            _signIn++;
            Forget(WidgetSnapshot.Loading);
        }
        SessionChanged(session, EventArgs.Empty);
    }

    /// <summary>Nothing of the account before is left, and all of it is due.</summary>
    private void Forget(WidgetSnapshot snapshot)
    {
        _current = snapshot;
        _failures = 0;
        _hold = _clock.GetUtcNow();
        AllDue();
    }

    private void AllDue()
    {
        foreach (var part in _parts.Values) (part.Fetched, part.Retry, part.Failures) = (null, null, 0);
    }

    /// <summary>Off while no widget can be seen: none on the desktop, all put away, or nobody at the computer. What fell due meanwhile is asked for when it is on again.</summary>
    public void Run(bool on)
    {
        lock (_gate)
        {
            if (on == (_timer is not null) || _closed.IsCancellationRequested) return;
            if (on)
            {
                _timer = _clock.CreateTimer(_ => _ = TickAsync(), null, TimeSpan.Zero, Pulse);
            }
            else
            {
                _timer!.Dispose();
                _timer = null;
            }
        }
    }

    /// <summary>Asked for by a person: now, whatever the schedule says, unless the figures are seconds old.</summary>
    public Task RefreshAsync()
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            if (_current is { Problem: WidgetProblem.None } && _parts.Values.All(p => p.Retry is null && p.Fetched is { } at && now - at < Settled)) return Task.CompletedTask;
            _hold = now;
            _failures = 0;
            AllDue();
        }
        return TickAsync();
    }

    /// <summary>The computer woke or the network came back: a wait after a failure ends here.</summary>
    public Task WakeAsync()
    {
        lock (_gate)
        {
            if (_current.Problem is WidgetProblem.Offline or WidgetProblem.Failed)
            {
                _hold = _clock.GetUtcNow();
                foreach (var part in _parts.Values) part.Retry = null;
            }
        }
        return TickAsync();
    }

    internal async Task TickAsync()
    {
        ToolsSession session;
        int signIn;
        IReadOnlyList<WidgetAsk> asks;
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            if (_busy || _session is null || _closed.IsCancellationRequested || now < NextDue()) return;
            session = _session;
            if (session.State is not (SessionState.Staff or SessionState.Unreachable)) return;
            _busy = true;
            signIn = _signIn;
            // What is due a moment later comes along, so parts that drifted apart are one request again
            asks = _parts.Values.Where(p => PartDue(p) <= now + Pulse * 2).Select(p => p.Ask).ToList();
        }
        try
        {
            Set(session, c => c with { Refreshing = true });
            if (session.State == SessionState.Unreachable)
            {
                // Started before the network was up: the sign-in has to be looked at again before there is anything to ask with
                await session.CheckAsync(_closed.Token).ConfigureAwait(false);
                if (session.State == SessionState.Unreachable) Answered(signIn, asks, new WidgetAnswer(WidgetOutcome.Offline));
                lock (_gate)
                {
                    if (!ReferenceEquals(session, _session) || session.State != SessionState.Staff) return;
                    signIn = _signIn;
                }
            }
            Answered(signIn, asks, await FetchAsync(session, asks, _closed.Token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _log?.Invoke("The figures could not be read: " + ex.GetType().Name);
            Answered(signIn, asks, new WidgetAnswer(ex is Core.AunException.Network ? WidgetOutcome.Offline : WidgetOutcome.Failed));
        }
        finally
        {
            bool again;
            lock (_gate)
            {
                _busy = false;
                // The account signed in, or the widget added, meanwhile could not ask while this one was
                again = signIn != _signIn || (_timer is not null && _hold <= _clock.GetUtcNow() && _parts.Values.Any(p => p is { Fetched: null, Retry: null }));
            }
            Set(session, c => c with { Refreshing = c is { Summary: null, Problem: WidgetProblem.None } });
            if (again) await TickAsync().ConfigureAwait(false);
        }
    }

    private static async Task<WidgetAnswer> FetchAsync(ToolsSession session, IReadOnlyList<WidgetAsk> asks, CancellationToken ct)
    {
        if (await session.AccessTokenAsync(ct).ConfigureAwait(false) is not { } token) return new WidgetAnswer(WidgetOutcome.SignedOut);
        var answer = await session.Api.WidgetSummaryAsync(token, asks, ct).ConfigureAwait(false);
        if (answer.Outcome != WidgetOutcome.SignedOut) return answer;
        // Refused before its time (a role changed, the keys rotated): one new token, then it is a sign-out
        if (await session.RefreshAccessTokenAsync(ct).ConfigureAwait(false) is not { } fresh) return answer;
        return await session.Api.WidgetSummaryAsync(fresh, asks, ct).ConfigureAwait(false);
    }

    private void Answered(int signIn, IReadOnlyList<WidgetAsk> asks, WidgetAnswer answer)
    {
        var now = _clock.GetUtcNow();
        lock (_gate)
        {
            if (signIn != _signIn) return;
            var problem = answer.Outcome switch
            {
                WidgetOutcome.Ok => WidgetProblem.None,
                WidgetOutcome.SignedOut => WidgetProblem.SignedOut,
                WidgetOutcome.NeedsPasskey => WidgetProblem.NeedsPasskey,
                WidgetOutcome.NotStaff => WidgetProblem.NotStaff,
                WidgetOutcome.NotThere => WidgetProblem.NotThere,
                WidgetOutcome.Offline => WidgetProblem.Offline,
                _ => WidgetProblem.Failed,
            };
            if (answer is { Outcome: WidgetOutcome.Ok, Summary: { } summary })
            {
                foreach (var ask in asks)
                {
                    // Taken away, or asked for another period, while the answer was on its way
                    if (!_parts.TryGetValue(ask.Kind, out var part) || part.Ask.Days != ask.Days) continue;
                    if (summary[ask.Kind]?.State == SectionState.Failed) part.Retry = now + Spread(Waits[Math.Min(part.Failures++, Waits.Length - 1)]);
                    else (part.Fetched, part.Retry, part.Failures, part.Keep, part.Spread) = (now, null, 0, summary[ask.Kind]?.Figures?.Keep ?? Usual, _jitter());
                }
                _current = new WidgetSnapshot(_current.Summary?.With(summary) ?? summary, now, WidgetProblem.None, _current.Refreshing);
                _failures = 0;
                _hold = now;
            }
            else
            {
                // What an account may not see any more is not kept on the desktop
                var keep = problem is WidgetProblem.Offline or WidgetProblem.Failed or WidgetProblem.NotThere;
                _current = new WidgetSnapshot(keep ? _current.Summary : null, keep ? _current.At : null, problem, _current.Refreshing);
                // Neither of these comes right by asking again and again
                var wait = problem is WidgetProblem.NotThere or WidgetProblem.NotStaff or WidgetProblem.NeedsPasskey ? Usual : Waits[Math.Min(_failures, Waits.Length - 1)];
                _failures++;
                _hold = now + Spread(wait);
                // A person's refresh, or the first figures, must still come once the server answers, also when nothing is due by itself
                foreach (var ask in asks) if (_parts.TryGetValue(ask.Kind, out var part)) part.Fetched = null;
            }
            if (answer.RetryAfter is { } asked && now + Least(asked, TimeSpan.FromHours(1)) is var until && until > _hold) _hold = until;
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private TimeSpan Spread(TimeSpan wait) => wait + wait * 0.1 * _jitter();
    private static TimeSpan Least(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private void SessionChanged(object? sender, EventArgs e)
    {
        ToolsSession session;
        lock (_gate)
        {
            if (_session is null || !ReferenceEquals(sender, _session)) return;
            session = _session;
            switch (session.State)
            {
                case SessionState.SignedOut:
                case SessionState.SigningIn:
                    _account = null;
                    _signIn++;
                    _current = new WidgetSnapshot(null, null, WidgetProblem.SignedOut, false);
                    break;
                case SessionState.NotStaff:
                    _account = null;
                    _signIn++;
                    _current = new WidgetSnapshot(null, null, WidgetProblem.NotStaff, false);
                    break;
                case SessionState.Unreachable:
                    if (_current.Problem == WidgetProblem.None) _current = _current with { Problem = WidgetProblem.Offline, Refreshing = false };
                    if (!_busy) _hold = _clock.GetUtcNow() + Waits[Math.Min(_failures, Waits.Length - 1)];
                    break;
                case SessionState.Staff:
                    if (session.Account?.UserId != _account)
                    {
                        _account = session.Account?.UserId;
                        _signIn++;
                        Forget(WidgetSnapshot.Loading);
                    }
                    else if (_current.Problem is WidgetProblem.SignedOut or WidgetProblem.Offline) _hold = _clock.GetUtcNow();
                    break;
            }
        }
        Changed?.Invoke(this, EventArgs.Empty);
        if (session.State == SessionState.Staff && Running) _ = TickAsync();
    }

    private void Set(ToolsSession session, Func<WidgetSnapshot, WidgetSnapshot> change)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(session, _session)) return;
            var next = change(_current);
            if (next == _current) return;
            _current = next;
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        Run(false);
        lock (_gate)
        {
            if (_session is { } session) session.Changed -= SessionChanged;
            _session = null;
        }
        _closed.Cancel();
    }
}
