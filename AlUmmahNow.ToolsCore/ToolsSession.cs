using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AlUmmahNow.Core;
using AlUmmahNow.ToolsCore.Tenancy;

namespace AlUmmahNow.ToolsCore;

/// <summary>The signed-in account as the shell shows it.</summary>
public sealed record ToolsAccount(string UserId, string? Email, string? DisplayName);

/// <summary>The part of aun-core's AuthManager the app uses; faked in tests.</summary>
public interface IAuthBackend : IDisposable
{
    /// <summary>Starts a PKCE login for this loopback redirect and returns the URL to open</summary>
    string BeginLogin(string redirectUri);
    Task<ToolsAccount> CompleteLoginAsync(string redirect);
    /// <summary>The saved account, unless there is none or it needs a fresh sign-in</summary>
    ToolsAccount? Active();
    /// <summary>A fresh access token (refreshed by the core), or null when signed out</summary>
    Task<string?> AccessTokenAsync();
    /// <summary>Forces a refresh of the active account's access token (e.g. after HTTP 401), or null when signed out</summary>
    Task<string?> RefreshAccessTokenAsync() => AccessTokenAsync();
    Task SignOutAsync(string userId);
}

public enum SessionState
{
    /// <summary>Starting up: reading the saved sign-in</summary>
    Starting,
    SignedOut,
    /// <summary>The browser is open, waiting for the redirect</summary>
    SigningIn,
    /// <summary>Asking admin-api whether the account is staff</summary>
    Checking,
    Staff,
    NotStaff,
    /// <summary>Signed in, but admin-api could not be reached: Try again</summary>
    Unreachable,
}

/// <summary>
/// Sign-in for one environment of one brand (wiki TOOLS-ADMIN TA-10): the system browser with PKCE and a
/// loopback redirect (aun-core), tokens in the OS store, then the staff check against admin-api.
/// Only an account with <c>imports:manage</c> gets past the sign-in screen.
/// </summary>
public sealed class ToolsSession : IDisposable
{
    private readonly IAuthBackend _auth;
    private readonly AdminApiClient _api;
    private readonly IBrowserLauncher _browser;
    private readonly TimeSpan _timeout;
    private readonly (string En, string Ar) _successPage;
    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private CancellationTokenSource? _signIn;
    private Uri? _pendingSignIn;

    public ToolsSession(ToolsEnvironment environment, IAuthBackend auth, AdminApiClient api, IBrowserLauncher browser, (string En, string Ar) successPage, TimeSpan? timeout = null)
    {
        Environment = environment;
        _auth = auth;
        _api = api;
        _browser = browser;
        _successPage = successPage;
        _timeout = timeout ?? TimeSpan.FromMinutes(5);
    }

    public ToolsEnvironment Environment { get; }
    public SessionState State { get; private set; } = SessionState.Starting;
    public ToolsAccount? Account { get; private set; }
    public StaffProfile? Profile { get; private set; }
    /// <summary>Why the last sign-in failed, until the next one starts</summary>
    public SignInFailure? LastFailure { get; private set; }

    public event EventHandler? Changed;

    public AdminApiClient Api => _api;

    /// <summary>At start: a saved sign-in goes straight to the staff check.</summary>
    public async Task RestoreAsync(CancellationToken ct = default)
    {
        ToolsAccount? saved;
        try
        {
            saved = _auth.Active();
        }
        catch (AunException)
        {
            saved = null;
        }

        if (saved is null)
        {
            Set(SessionState.SignedOut, null);
            return;
        }

        Account = saved;
        await CheckAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Opens the browser and waits for the redirect, then checks staff.</summary>
    public async Task SignInAsync(CancellationToken ct = default)
    {
        // A second Sign in replaces the first attempt (its listener closes)
        _signIn?.Cancel();
        using var user = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var timeout = new CancellationTokenSource(_timeout);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(user.Token, timeout.Token);
        _signIn = user;
        LastFailure = null;
        Set(SessionState.SigningIn, null);
        SignInFailure? failure = null;
        try
        {
            using var loopback = new LoopbackRedirect(_successPage.En, _successPage.Ar);
            var url = new Uri(_auth.BeginLogin(loopback.RedirectUri));
            _pendingSignIn = url;
            _browser.Open(url);
            var redirect = await loopback.WaitAsync(both.Token).ConfigureAwait(false);
            Account = await _auth.CompleteLoginAsync(redirect).ConfigureAwait(false);
            if (!await SignedInHereAsync(ct).ConfigureAwait(false))
            {
                // Another brand's sign-in: nothing of it is kept in this one's store
                await _auth.SignOutAsync(Account.UserId).ConfigureAwait(false);
                failure = SignInFailure.Failed;
            }
        }
        catch (OperationCanceledException)
        {
            failure = timeout.IsCancellationRequested && !user.IsCancellationRequested ? SignInFailure.TimedOut : SignInFailure.Cancelled;
        }
        catch (AunException.Cancelled)
        {
            failure = SignInFailure.Cancelled;
        }
        catch (AunException.Network)
        {
            failure = SignInFailure.Offline;
        }
        catch (SignInFailedException ex)
        {
            failure = timeout.IsCancellationRequested ? SignInFailure.TimedOut : user.IsCancellationRequested ? SignInFailure.Cancelled : ex.Reason;
        }
        catch (AunException)
        {
            failure = SignInFailure.Failed;
        }

        var superseded = !ReferenceEquals(_signIn, user);
        if (!superseded)
        {
            _signIn = null;
            _pendingSignIn = null;
        }
        // A replaced attempt leaves the state to the one that replaced it
        if (superseded) return;
        if (failure is { } reason)
        {
            Fail(reason);
            return;
        }

        await CheckAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Stops a sign-in that is waiting for the browser.</summary>
    public void CancelSignIn() => _signIn?.Cancel();

    /// <summary>Opens the waiting sign-in page again, for a browser tab that was closed or lost.</summary>
    public bool ReopenSignInPage()
    {
        if (State != SessionState.SigningIn || _pendingSignIn is not { } url) return false;
        _browser.Open(url);
        return true;
    }

    /// <summary>Asks admin-api who the account is; also the "Try again" of the Unreachable screen.</summary>
    public async Task CheckAsync(CancellationToken ct = default)
    {
        Set(SessionState.Checking, null);
        string? token;
        try
        {
            token = await FetchTokenAsync(() => _auth.AccessTokenAsync(), ct).ConfigureAwait(false);
        }
        catch (AunException ex) when (!IsSignedOutAuthError(ex))
        {
            Set(SessionState.Unreachable, null);
            return;
        }
        catch (AunException)
        {
            token = null;
        }

        if (token is null)
        {
            // The refresh token was refused (expired, revoked, or not staff on refresh)
            Account = null;
            Set(SessionState.SignedOut, null);
            return;
        }

        var check = await _api.CheckStaffAsync(token, ct).ConfigureAwait(false);
        switch (check.Outcome)
        {
            case StaffCheckOutcome.Staff:
                Set(SessionState.Staff, check.Profile);
                break;
            case StaffCheckOutcome.NotStaff:
                Set(SessionState.NotStaff, check.Profile);
                break;
            case StaffCheckOutcome.SignedOut:
                await SignOutAsync().ConfigureAwait(false);
                break;
            default:
                Set(SessionState.Unreachable, null);
                break;
        }
    }

    /// <summary>Signs out here and revokes the refresh token at Auth (RFC 7009).</summary>
    public async Task SignOutAsync()
    {
        var id = Account?.UserId;
        Account = null;
        if (id is not null)
        {
            try
            {
                await _auth.SignOutAsync(id).ConfigureAwait(false);
            }
            catch (AunException)
            {
                // The tokens are deleted locally even when Auth can't be reached to revoke them
            }
        }

        Set(SessionState.SignedOut, null);
    }

    /// <summary>
    /// A token for admin-api calls, or null when signed out.
    /// Concurrent callers are serialized so a rotating refresh token is never spent twice.
    /// Non-sign-out failures (network, server, storage, internal) propagate so callers can retry instead of treating them as signed out.
    /// </summary>
    public async Task<string?> AccessTokenAsync(CancellationToken ct = default)
    {
        try
        {
            return await FetchTokenAsync(() => _auth.AccessTokenAsync(), ct).ConfigureAwait(false);
        }
        catch (AunException ex) when (IsSignedOutAuthError(ex))
        {
            return null;
        }
    }

    /// <summary>
    /// Forces a refresh of the active account's access token (e.g. after an early HTTP 401), or null when signed out.
    /// Serialized with <see cref="AccessTokenAsync"/> so concurrent callers never spend a rotating refresh token twice.
    /// </summary>
    public async Task<string?> RefreshAccessTokenAsync(CancellationToken ct = default)
    {
        try
        {
            return await FetchTokenAsync(() => _auth.RefreshAccessTokenAsync(), ct).ConfigureAwait(false);
        }
        catch (AunException ex) when (IsSignedOutAuthError(ex))
        {
            return null;
        }
    }

    /// <summary>Only genuine auth rejections (401 / invalid_grant) mean the user is signed out; all other errors are retryable/unreachable.</summary>
    internal static bool IsSignedOutAuthError(AunException ex) => ex switch
    {
        AunException.Unauthorized => true,
        AunException.Http http => http.status == 401,
        _ => false,
    };

    /// <summary>The new sign-in's token is this brand's. Whether one can be had at all is <see cref="CheckAsync"/>'s to say.</summary>
    private async Task<bool> SignedInHereAsync(CancellationToken ct)
    {
        try
        {
            return await FetchTokenAsync(() => _auth.AccessTokenAsync(), ct, refuse: false).ConfigureAwait(false) is not { } token || BrandToken.Belongs(Environment.BrandId, token);
        }
        catch (AunException)
        {
            return true;
        }
    }

    /// <summary>A token of another brand is never handed out: it counts as signed out here.</summary>
    private async Task<string?> FetchTokenAsync(Func<Task<string?>> fetch, CancellationToken ct, bool refuse = true)
    {
        await _tokenGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var token = await fetch().ConfigureAwait(false);
            return refuse && token is not null && !BrandToken.Belongs(Environment.BrandId, token) ? null : token;
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    private void Fail(SignInFailure reason)
    {
        LastFailure = reason;
        Account = null;
        Set(SessionState.SignedOut, null);
    }

    private void Set(SessionState state, StaffProfile? profile)
    {
        State = state;
        Profile = profile;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        _signIn?.Cancel();
        _auth.Dispose();
    }
}

/// <summary><see cref="IAuthBackend"/> on aun-core's AuthManager (as Desktop Studio and Admin).</summary>
public sealed class CoreAuthBackend : IAuthBackend
{
    private static readonly string[] Scopes = { "openid", "profile", "email", "offline_access" };
    /// <summary>The client's registered loopback redirect (no port); each sign-in passes its own port</summary>
    public const string RegisteredRedirect = "http://127.0.0.1" + LoopbackRedirect.CallbackPath;

    private const string ActiveKey = "aun/auth/active";
    private const string AccountPrefix = "aun/auth/account/";
    private readonly AuthManager _manager;
    private readonly string _brandId;
    /// <summary>The account whose saved tokens were found to be this brand's</summary>
    private string? _checkedUser;
    private readonly ISecureStore _store;
    private readonly object _storeGate = new();
    private int _signingOut;
    private long _signOutEpoch;

    public CoreAuthBackend(ToolsEnvironment environment, ISecureStore store)
    {
        _store = store;
        _brandId = environment.BrandId;
        _manager = new AuthManager(
            new AuthConfig(environment.Issuer.AbsoluteUri.TrimEnd('/'), environment.ClientId, RegisteredRedirect, Scopes, null, null, null),
            new SecureStorageAdapter(store));
    }

    public string BeginLogin(string redirectUri) => _manager.BeginLoginWithRedirect(LoginPrompt.Default, redirectUri).Url;

    public async Task<ToolsAccount> CompleteLoginAsync(string redirect)
    {
        var info = await _manager.CompleteLogin(redirect).ConfigureAwait(false);
        return new ToolsAccount(info.UserId, info.Email, info.DisplayName);
    }

    public ToolsAccount? Active()
    {
        var a = _manager.ActiveAccount();
        return a is { NeedsReauth: false } && SecureStorageAdapter.Guard(() => IsOwnLocked(a.UserId)) ? new ToolsAccount(a.UserId, a.Email, a.DisplayName) : null;
    }

    public Task<string?> AccessTokenAsync() => RunTokenLookupAsync(expireFirst: false);

    /// <summary>
    /// Forces a refresh via aun-core's <see cref="AuthManager.AccessToken"/> by expiring the active account's
    /// cached <c>expires_at_ms</c> in the store first (pinned aun-core 0.4.0-rc.7 does not expose a separate force-refresh FFI).
    /// </summary>
    public Task<string?> RefreshAccessTokenAsync() => RunTokenLookupAsync(expireFirst: true);

    private async Task<string?> RunTokenLookupAsync(bool expireFirst)
    {
        var (userId, epoch, tokenTask) = StartTokenLookupLocked(expireFirst);
        if (userId is null || tokenTask is null) return null;

        try
        {
            var token = await tokenTask.ConfigureAwait(false);
            if (token is null) return null;
            return IsStillActiveAccount(userId, epoch) ? token : null;
        }
        catch when (HasSignedOutSince(epoch))
        {
            return null;
        }
    }

    private (string? UserId, long Epoch, Task<string?>? TokenTask) StartTokenLookupLocked(bool expireFirst) =>
        SecureStorageAdapter.Guard(() =>
        {
            lock (_storeGate)
            {
                var epoch = _signOutEpoch;
                if (_signingOut > 0) return ((string?)null, epoch, (Task<string?>?)null);
                var activeBytes = _store.Get(ActiveKey);
                if (activeBytes is not { Length: > 0 }) return ((string?)null, epoch, (Task<string?>?)null);
                var userId = Encoding.UTF8.GetString(activeBytes);
                if (string.IsNullOrEmpty(userId)) return ((string?)null, epoch, (Task<string?>?)null);
                // Before anything of it is sent: a refresh would give another brand's token to this one's server
                if (!IsOwnLocked(userId)) return ((string?)null, epoch, (Task<string?>?)null);
                if (expireFirst && !ExpireAccountLocked(userId)) return ((string?)null, epoch, (Task<string?>?)null);
                // Start the FFI lookup before releasing _storeGate so SignOutAsync cannot begin in between.
                return (userId, epoch, _manager.AccessToken());
            }
        });

    /// <summary>The saved session is this brand's, by the tokens in it (a store copied from another brand's is not).</summary>
    private bool IsOwnLocked(string userId)
    {
        lock (_storeGate)
        {
            if (_checkedUser == userId) return true;
            if (_store.Get(AccountPrefix + userId) is { Length: > 0 } bytes)
            {
                try
                {
                    if (JsonNode.Parse(bytes) is JsonObject root && root["tokens"] is JsonObject tokens
                        && new[] { tokens["access_token"], tokens["id_token"] }.Any(t => t is JsonValue v && v.TryGetValue<string>(out var token) && !BrandToken.Belongs(_brandId, token)))
                        return false;
                }
                catch (Exception ex) when (ex is JsonException or ArgumentException)
                {
                    // A record that cannot be read is the core's to report
                    return true;
                }
            }
            _checkedUser = userId;
            return true;
        }
    }

    private bool HasSignedOutSince(long expectedEpoch)
    {
        lock (_storeGate) return _signingOut > 0 || _signOutEpoch != expectedEpoch;
    }

    public async Task SignOutAsync(string userId)
    {
        lock (_storeGate)
        {
            _signingOut++;
            _checkedUser = null;
            _signOutEpoch++;
        }
        try
        {
            await _manager.SignOutAndRevoke(userId).ConfigureAwait(false);
        }
        finally
        {
            lock (_storeGate) _signingOut--;
        }
    }

    public void Dispose() => _manager.Dispose();

    private bool IsStillActiveAccount(string expectedUserId, long expectedEpoch) =>
        SecureStorageAdapter.Guard(() =>
        {
            lock (_storeGate)
            {
                if (_signingOut > 0 || _signOutEpoch != expectedEpoch) return false;
                var activeBytes = _store.Get(ActiveKey);
                if (activeBytes is not { Length: > 0 }) return false;
                return string.Equals(Encoding.UTF8.GetString(activeBytes), expectedUserId, StringComparison.Ordinal);
            }
        });

    private bool ExpireAccountLocked(string userId)
    {
        var accountKey = AccountPrefix + userId;
        var accountBytes = _store.Get(accountKey);
        if (accountBytes is not { Length: > 0 }) return false;
        try
        {
            if (JsonNode.Parse(accountBytes) is not JsonObject root)
                throw new AunException.Storage("Invalid account record: expected JSON object");
            if (root["info"] is JsonObject info && info["needs_reauth"] is JsonValue nr && nr.TryGetValue<bool>(out var needsReauth) && needsReauth)
                return false;
            if (root["tokens"] is not JsonObject tokens)
                throw new AunException.Storage("Invalid account record: missing tokens");
            if (tokens["refresh_token"] is not JsonValue rt || !rt.TryGetValue<string>(out var rtStr) || string.IsNullOrEmpty(rtStr))
                return false;
            tokens["expires_at_ms"] = 0L;
            _store.Set(accountKey, JsonSerializer.SerializeToUtf8Bytes(root));
            return true;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            throw new AunException.Storage(ex.GetType().Name + ": " + ex.Message);
        }
    }
}
