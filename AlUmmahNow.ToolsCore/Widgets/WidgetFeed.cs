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
/// One fetch for all the widgets. It asks every 15 minutes, soon after the computer wakes (a due time that passed while it
/// slept is due at once), and less and less often while the server does not answer. The figures of an account are dropped
/// the moment it signs out or another environment opens; nothing is written to disk or to the log.
/// </summary>
public sealed class WidgetFeed : IDisposable
{
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan Pulse = TimeSpan.FromSeconds(15);
    /// <summary>A second Refresh this soon after a good answer has nothing new to bring</summary>
    private static readonly TimeSpan Settled = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan[] Waits = [TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(8), Every];

    private readonly TimeProvider _clock;
    private readonly Func<double> _jitter;
    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _closed = new();
    private ToolsSession? _session;
    private string? _account;
    /// <summary>One more with every sign-in, sign-out and environment: an answer asked for under another one is dropped</summary>
    private int _signIn;
    private WidgetSnapshot _current = WidgetSnapshot.Loading;
    private DateTimeOffset _due;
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
        _due = _clock.GetUtcNow();
    }

    /// <summary>Raised on any thread</summary>
    public event EventHandler? Changed;

    public WidgetSnapshot Current { get { lock (_gate) return _current; } }

    /// <summary>When the next fetch is due</summary>
    public DateTimeOffset Due { get { lock (_gate) return _due; } }

    public bool Running { get { lock (_gate) return _timer is not null; } }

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
            _current = WidgetSnapshot.Loading;
            _failures = 0;
            _due = _clock.GetUtcNow();
        }
        SessionChanged(session, EventArgs.Empty);
    }

    /// <summary>With no widget on the desktop nothing is asked.</summary>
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
            if (_current is { Problem: WidgetProblem.None, At: { } at } && _clock.GetUtcNow() - at < Settled) return Task.CompletedTask;
            _due = _clock.GetUtcNow();
            _failures = 0;
        }
        return TickAsync();
    }

    /// <summary>The computer woke or the network came back: a wait after a failure ends here.</summary>
    public Task WakeAsync()
    {
        lock (_gate)
        {
            if (_current.Problem is not (WidgetProblem.Offline or WidgetProblem.Failed) && _clock.GetUtcNow() < _due) return Task.CompletedTask;
            _due = _clock.GetUtcNow();
        }
        return TickAsync();
    }

    internal async Task TickAsync()
    {
        ToolsSession session;
        int signIn;
        lock (_gate)
        {
            if (_busy || _session is null || _closed.IsCancellationRequested || _clock.GetUtcNow() < _due) return;
            session = _session;
            if (session.State is not (SessionState.Staff or SessionState.Unreachable)) return;
            _busy = true;
            signIn = _signIn;
        }
        try
        {
            Set(session, c => c with { Refreshing = true });
            if (session.State == SessionState.Unreachable)
            {
                // Started before the network was up: the sign-in has to be looked at again before there is anything to ask with
                await session.CheckAsync(_closed.Token).ConfigureAwait(false);
                if (session.State == SessionState.Unreachable) Answered(signIn, new WidgetAnswer(WidgetOutcome.Offline));
                lock (_gate)
                {
                    if (!ReferenceEquals(session, _session) || session.State != SessionState.Staff) return;
                    signIn = _signIn;
                }
            }
            Answered(signIn, await FetchAsync(session, _closed.Token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _log?.Invoke("The figures could not be read: " + ex.GetType().Name);
            Answered(signIn, new WidgetAnswer(ex is Core.AunException.Network ? WidgetOutcome.Offline : WidgetOutcome.Failed));
        }
        finally
        {
            bool dropped;
            lock (_gate)
            {
                _busy = false;
                dropped = signIn != _signIn;
            }
            Set(session, c => c with { Refreshing = c is { Summary: null, Problem: WidgetProblem.None } });
            // The account signed in meanwhile could not ask while this one was
            if (dropped) await TickAsync().ConfigureAwait(false);
        }
    }

    private static async Task<WidgetAnswer> FetchAsync(ToolsSession session, CancellationToken ct)
    {
        if (await session.AccessTokenAsync(ct).ConfigureAwait(false) is not { } token) return new WidgetAnswer(WidgetOutcome.SignedOut);
        var answer = await session.Api.WidgetSummaryAsync(token, ct).ConfigureAwait(false);
        if (answer.Outcome != WidgetOutcome.SignedOut) return answer;
        // Refused before its time (a role changed, the keys rotated): one new token, then it is a sign-out
        if (await session.RefreshAccessTokenAsync(ct).ConfigureAwait(false) is not { } fresh) return answer;
        return await session.Api.WidgetSummaryAsync(fresh, ct).ConfigureAwait(false);
    }

    private void Answered(int signIn, WidgetAnswer answer)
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
            var partly = false;
            if (answer is { Outcome: WidgetOutcome.Ok, Summary: { } summary })
            {
                (summary, partly) = Keep(summary, _current.Summary);
                _current = new WidgetSnapshot(summary, now, WidgetProblem.None, _current.Refreshing);
            }
            else
            {
                // What an account may not see any more is not kept on the desktop
                var keep = problem is WidgetProblem.Offline or WidgetProblem.Failed or WidgetProblem.NotThere;
                _current = new WidgetSnapshot(keep ? _current.Summary : null, keep ? _current.At : null, problem, _current.Refreshing);
            }
            var well = problem == WidgetProblem.None && !partly;
            var wait = well ? Every : Waits[Math.Min(_failures, Waits.Length - 1)];
            // Neither comes right by asking again and again
            if (problem is WidgetProblem.NotThere or WidgetProblem.NotStaff or WidgetProblem.NeedsPasskey) wait = Every;
            if (answer.RetryAfter is { } asked && asked > wait) wait = asked < TimeSpan.FromHours(1) ? asked : TimeSpan.FromHours(1);
            _failures = well ? 0 : _failures + 1;
            _due = now + wait + wait * 0.1 * _jitter();
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>A part the server could not read this time keeps its last figures; their own time tells how old they are.</summary>
    private static (WidgetSummary Summary, bool Partly) Keep(WidgetSummary now, WidgetSummary? before)
    {
        var partly = now.Users.State == SectionState.Failed || now.Visits.State == SectionState.Failed || now.Costs.State == SectionState.Failed;
        if (!partly || before is null) return (now, partly);
        return (new WidgetSummary(Old(now.Users, before.Users), Old(now.Visits, before.Visits), Old(now.Costs, before.Costs)), partly);

        static WidgetSection<T> Old<T>(WidgetSection<T> now, WidgetSection<T> before) where T : class =>
            now.State == SectionState.Failed && before.Figures is not null ? before with { Held = true } : now;
    }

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
                    if (!_busy) _due = _clock.GetUtcNow() + Waits[Math.Min(_failures, Waits.Length - 1)];
                    break;
                case SessionState.Staff:
                    if (session.Account?.UserId != _account)
                    {
                        _account = session.Account?.UserId;
                        _signIn++;
                        _current = WidgetSnapshot.Loading;
                        _failures = 0;
                        _due = _clock.GetUtcNow();
                    }
                    else if (_current.Problem is WidgetProblem.SignedOut or WidgetProblem.Offline) _due = _clock.GetUtcNow();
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
