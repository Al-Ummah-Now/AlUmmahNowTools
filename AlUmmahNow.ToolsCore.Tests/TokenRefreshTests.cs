using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AlUmmahNow.Core;
using AlUmmahNow.ToolsCore;
using AlUmmahNow.ToolsCore.Import;
using Xunit;

namespace AlUmmahNow.ToolsCore.Tests;

public class TokenRefreshTests
{
    private static readonly Uri Admin = new("https://admin.api.example");

    private static HttpResponseMessage TranslationsOk(string language = "en") =>
        FakeHandler.Json(HttpStatusCode.OK, $"{{\"success\":true,\"result\":{{\"results\":[{{\"language\":\"{language}\",\"jobId\":\"job-1\",\"status\":\"queued\"}}]}}}}");

    /// <summary>
    /// Simulates an OAuth backend with rotating refresh tokens: if two callers refresh concurrently,
    /// both spend the same refresh token, the server revokes the session, and both fail signed out.
    /// </summary>
    private sealed class RotatingRefreshBackend : IAuthBackend
    {
        private readonly TaskCompletionSource _bothEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _inFlight;
        private int _maxConcurrent;
        private int _refreshes;
        private bool _revoked;
        private string? _token;

        public RotatingRefreshBackend(string? initialToken = null) => _token = initialToken;

        public int Refreshes => Volatile.Read(ref _refreshes);
        public int MaxConcurrent => Volatile.Read(ref _maxConcurrent);
        public bool Revoked => Volatile.Read(ref _revoked);

        public string BeginLogin(string redirectUri) => "https://auth.example/authorize";
        public Task<ToolsAccount> CompleteLoginAsync(string redirect) => Task.FromResult(new ToolsAccount("usr_1", "staff@example.org", "Staff"));
        public ToolsAccount? Active() => new("usr_1", "staff@example.org", "Staff");
        public Task SignOutAsync(string userId) => Task.CompletedTask;
        public void Dispose() { }

        public async Task<string?> AccessTokenAsync()
        {
            if (_revoked) return null;
            if (_token is { } cached) return cached;

            var current = Interlocked.Increment(ref _inFlight);
            UpdateMax(current);
            try
            {
                if (current > 1)
                {
                    _bothEntered.TrySetResult();
                    _revoked = true;
                    return null;
                }

                // Wait briefly so an unserialized second caller overlaps inside the refresh window
                await Task.WhenAny(_bothEntered.Task, Task.Delay(50));
                if (_revoked) return null;

                var n = Interlocked.Increment(ref _refreshes);
                _token = $"fresh-tok-{n}";
                return _token;
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }

        private void UpdateMax(int current)
        {
            int observed;
            while ((observed = Volatile.Read(ref _maxConcurrent)) < current)
                Interlocked.CompareExchange(ref _maxConcurrent, current, observed);
        }
    }

    [Fact]
    public async Task Concurrent_translate_calls_serialize_token_refresh_on_rotating_refresh_token()
    {
        using var backend = new RotatingRefreshBackend();
        var handler = new FakeHandler { Answer = _ => TranslationsOk() };
        var api = new ImportApiClient(Admin, _ => backend.AccessTokenAsync(), handler);

        var t1 = api.RequestTranslationsAsync("item-1", "ar", ["en"]);
        var t2 = api.RequestTranslationsAsync("item-2", "ar", ["en"]);
        var results = await Task.WhenAll(t1, t2);

        Assert.False(backend.Revoked);
        Assert.Equal(1, backend.MaxConcurrent);
        Assert.Equal(1, backend.Refreshes);
        Assert.All(results, r => Assert.Equal("job-1", Assert.Single(r).JobId));
        Assert.All(handler.Requests, req => Assert.Equal("Bearer fresh-tok-1", req.Headers.Authorization!.ToString()));
    }

    [Fact]
    public async Task Concurrent_session_access_token_calls_serialize_on_rotating_refresh_token()
    {
        using var backend = new RotatingRefreshBackend();
        using var session = new ToolsSession(
            ToolsEnvironment.Qa,
            backend,
            new AdminApiClient(ToolsEnvironment.Qa.AdminApi, new FakeHandler()),
            new FakeBrowser(),
            ("Signed in", "تم"));

        var tokens = await Task.WhenAll(session.AccessTokenAsync(), session.AccessTokenAsync());

        Assert.False(backend.Revoked);
        Assert.Equal(1, backend.MaxConcurrent);
        Assert.Equal(1, backend.Refreshes);
        Assert.Equal(new string?[] { "fresh-tok-1", "fresh-tok-1" }, tokens);
    }

    private sealed class AsyncHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        public readonly List<HttpRequestMessage> Requests = [];
        private readonly object _gate = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (_gate) Requests.Add(request);
            return answer(request, cancellationToken);
        }
    }

    [Fact]
    public async Task Http_401_on_translate_refreshes_once_single_flight_and_retries_concurrent_requests()
    {
        var tokenState = "tok-old";
        var tokenCalls = 0;
        var initialGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var initialSeen = 0;

        var handler = new AsyncHandler(async (req, ct) =>
        {
            var auth = req.Headers.Authorization?.Parameter;
            if (auth == "tok-old")
            {
                if (Interlocked.Increment(ref initialSeen) == 2)
                    initialGate.TrySetResult();
                // Hold until both requests have hit the server with tok-old so both get 401 simultaneously
                await initialGate.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                return FakeHandler.Json(HttpStatusCode.Unauthorized, "{\"success\":false,\"code\":\"unauthorized\",\"error\":\"Token expired\"}");
            }
            if (auth == "tok-new")
                return TranslationsOk();
            return FakeHandler.Json(HttpStatusCode.Unauthorized, "{\"success\":false,\"code\":\"unauthorized\",\"error\":\"Bad token\"}");
        });

        var refreshCalls = 0;
        var api = new ImportApiClient(Admin, async _ =>
        {
            var call = Interlocked.Increment(ref tokenCalls);
            // First two calls happen before expiry; once both have received tok-old, the next call refreshes to tok-new
            if (call <= 2) return tokenState;
            await Task.Delay(30);
            Interlocked.Increment(ref refreshCalls);
            tokenState = "tok-new";
            return tokenState;
        }, handler);

        var t1 = api.RequestTranslationsAsync("item-1", "ar", ["en"]);
        var t2 = api.RequestTranslationsAsync("item-2", "ar", ["en"]);
        var results = await Task.WhenAll(t1, t2);

        Assert.Equal(1, refreshCalls);
        Assert.All(results, r => Assert.Equal("job-1", Assert.Single(r).JobId));
        Assert.Equal(4, handler.Requests.Count);
        Assert.Equal(2, handler.Requests.Count(r => r.Headers.Authorization?.Parameter == "tok-old"));
        Assert.Equal(2, handler.Requests.Count(r => r.Headers.Authorization?.Parameter == "tok-new"));
    }

    [Fact]
    public async Task Explicit_refresh_callback_is_used_once_single_flight_after_401()
    {
        var initialGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var initialSeen = 0;
        var currentToken = "tok-old";
        var refreshCalls = 0;

        var handler = new AsyncHandler(async (req, ct) =>
        {
            var auth = req.Headers.Authorization?.Parameter;
            if (auth == "tok-old")
            {
                if (Interlocked.Increment(ref initialSeen) == 2)
                    initialGate.TrySetResult();
                await initialGate.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                return FakeHandler.Json(HttpStatusCode.Unauthorized, "{\"success\":false,\"code\":\"unauthorized\",\"error\":\"Expired\"}");
            }
            return auth == "tok-forced" ? TranslationsOk() : FakeHandler.Json(HttpStatusCode.Unauthorized, "{}");
        });

        var api = new ImportApiClient(
            Admin,
            _ => Task.FromResult<string?>(Volatile.Read(ref currentToken)),
            handler,
            refreshToken: async _ =>
            {
                await Task.Delay(30);
                Interlocked.Increment(ref refreshCalls);
                Volatile.Write(ref currentToken, "tok-forced");
                return "tok-forced";
            });

        var results = await Task.WhenAll(
            api.RequestTranslationsAsync("item-1", "ar", ["en"]),
            api.RequestTranslationsAsync("item-2", "ar", ["en"]));

        Assert.Equal(1, refreshCalls);
        Assert.All(results, r => Assert.Equal("job-1", Assert.Single(r).JobId));
    }

    [Fact]
    public async Task Http_401_transient_refresh_failure_is_retryable()
    {
        var handler = new FakeHandler
        {
            Answer = _ => FakeHandler.Json(HttpStatusCode.Unauthorized, "{\"success\":false,\"code\":\"unauthorized\",\"error\":\"Expired\"}"),
        };
        var calls = 0;
        var api = new ImportApiClient(Admin, _ =>
        {
            if (Interlocked.Increment(ref calls) == 1) return Task.FromResult<string?>("tok-old");
            return Task.FromException<string?>(new AunException.Network("auth unreachable"));
        }, handler);

        var ex = await Assert.ThrowsAsync<ImportApiException>(() => api.RequestTranslationsAsync("item-1", "ar", ["en"]));
        Assert.True(ex.IsRetryable);
        Assert.Equal(0, ex.Status);
    }

    [Fact]
    public async Task AtomicFile_WriteBytes_never_exposes_partial_reads_under_concurrency()
    {
        var dir = Path.Combine(Path.GetTempPath(), "aun-tools-atomic-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "token.bin");
        var payloadA = Enumerable.Repeat((byte)0xAA, 4096).ToArray();
        var payloadB = Enumerable.Repeat((byte)0xBB, 4096).ToArray();
        AtomicFile.WriteBytes(path, payloadA);

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            var writes = 0;
            var writer = Task.Run(() =>
            {
                var i = 0;
                while (!cts.IsCancellationRequested)
                {
                    try
                    {
                        AtomicFile.WriteBytes(path, (i++ & 1) == 0 ? payloadB : payloadA);
                        Interlocked.Increment(ref writes);
                    }
                    catch (Exception ex) when (OperatingSystem.IsWindows() && ex is IOException or UnauthorizedAccessException)
                    {
                        // Windows may still briefly reject an overlapping replace while a reader handle is open
                    }
                }
            });
            var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
            {
                while (!cts.IsCancellationRequested)
                {
                    var bytes = AtomicFile.TryReadBytes(path);
                    Assert.NotNull(bytes);
                    Assert.Equal(4096, bytes.Length);
                    var first = bytes[0];
                    Assert.True(first is 0xAA or 0xBB);
                    Assert.All(bytes, b => Assert.Equal(first, b));
                }
            })).ToArray();

            await Task.WhenAll(readers.Prepend(writer));
            Assert.True(writes > 0);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Http_401_does_not_loop_when_token_is_unchanged_or_signed_out()
    {
        var sameHandler = new FakeHandler
        {
            Answer = _ => FakeHandler.Json(HttpStatusCode.Unauthorized, "{\"success\":false,\"code\":\"unauthorized\",\"error\":\"Invalid token\"}"),
        };
        var sameApi = new ImportApiClient(Admin, _ => Task.FromResult<string?>("tok-same"), sameHandler);
        var sameEx = await Assert.ThrowsAsync<ImportApiException>(() => sameApi.RequestTranslationsAsync("item-1", "ar", ["en"]));
        Assert.Equal(401, sameEx.Status);
        Assert.Equal("unauthorized", sameEx.Code);
        Assert.Single(sameHandler.Requests);

        var calls = 0;
        var rejectedHandler = new FakeHandler
        {
            Answer = _ => FakeHandler.Json(HttpStatusCode.Unauthorized, "{\"success\":false,\"code\":\"unauthorized\",\"error\":\"Revoked\"}"),
        };
        var signedOutAfter401 = new ImportApiClient(Admin, _ => Task.FromResult<string?>(Interlocked.Increment(ref calls) == 1 ? "tok-old" : null), rejectedHandler);
        var signedOutEx = await Assert.ThrowsAsync<ImportApiException>(() => signedOutAfter401.RequestTranslationsAsync("item-1", "ar", ["en"]));
        Assert.Equal(401, signedOutEx.Status);
        Assert.Single(rejectedHandler.Requests);

        var rotateCalls = 0;
        var always401Handler = new FakeHandler
        {
            Answer = _ => FakeHandler.Json(HttpStatusCode.Unauthorized, "{\"success\":false,\"code\":\"unauthorized\",\"error\":\"Still refused\"}"),
        };
        var always401Api = new ImportApiClient(Admin, _ => Task.FromResult<string?>("tok-" + Interlocked.Increment(ref rotateCalls)), always401Handler);
        var retryEx = await Assert.ThrowsAsync<ImportApiException>(() => always401Api.RequestTranslationsAsync("item-1", "ar", ["en"]));
        Assert.Equal(401, retryEx.Status);
        Assert.Equal(2, always401Handler.Requests.Count);
    }

    [Fact]
    public async Task Transient_auth_refresh_errors_are_retryable_not_401_signed_out()
    {
        var auth = new FakeAuth { Saved = new ToolsAccount("usr_1", "staff@example.org", "Staff") };
        using var session = new ToolsSession(
            ToolsEnvironment.Qa,
            auth,
            new AdminApiClient(ToolsEnvironment.Qa.AdminApi, new FakeHandler()),
            new FakeBrowser(),
            ("Signed in", "تم"));
        var api = new ImportApiClient(Admin, _ => session.AccessTokenAsync(), new FakeHandler());

        Exception[] transientErrors =
        [
            new AunException.Network("connection reset"),
            new AunException.Offline(),
            new AunException.Storage("IOException: sharing violation"),
            new AunException.Internal("token response: expected value at line 1 column 1"),
            new AunException.Platform("native callback failed"),
            new AunException.Http(425, "too_early", "auth too early"),
            new AunException.Http(503, "unavailable", "auth temporarily down"),
            new AunException.RateLimited(3000),
        ];

        foreach (var err in transientErrors)
        {
            auth.TokenError = err;
            var ex = await Assert.ThrowsAsync<ImportApiException>(() => api.RequestTranslationsAsync("item-1", "ar", ["en"]));
            Assert.True(ex.IsRetryable, $"Expected {err.GetType().Name} to produce a retryable error, got {ex.Status} {ex.Code}");
            Assert.NotEqual(401, ex.Status);
            Assert.NotEqual("signed_out", ex.Code);
            if (err is AunException.Http { status: 425 })
                Assert.Equal(425, ex.Status);
            if (err is AunException.RateLimited)
                Assert.Equal(TimeSpan.FromSeconds(3), ex.RetryAfter);
        }

        // Genuine sign-out (null, Unauthorized, or HTTP 401) still produces non-retryable 401 signed_out
        auth.TokenError = new AunException.Unauthorized(null, "invalid_grant");
        var unauth = await Assert.ThrowsAsync<ImportApiException>(() => api.RequestTranslationsAsync("item-1", "ar", ["en"]));
        Assert.Equal(401, unauth.Status);
        Assert.Equal("signed_out", unauth.Code);
        Assert.False(unauth.IsRetryable);

        auth.TokenError = new AunException.Http(401, "unauthorized", "revoked");
        var http401 = await Assert.ThrowsAsync<ImportApiException>(() => api.RequestTranslationsAsync("item-1", "ar", ["en"]));
        Assert.Equal(401, http401.Status);
        Assert.Equal("signed_out", http401.Code);
        Assert.False(http401.IsRetryable);

        auth.TokenError = null;
        auth.Token = null;
        var signedOut = await Assert.ThrowsAsync<ImportApiException>(() => api.RequestTranslationsAsync("item-1", "ar", ["en"]));
        Assert.Equal(401, signedOut.Status);
        Assert.Equal("signed_out", signedOut.Code);
        Assert.False(signedOut.IsRetryable);
    }

    [Fact]
    public async Task Transient_auth_errors_during_staff_check_mark_session_unreachable_not_signed_out()
    {
        Exception[] transientErrors =
        [
            new AunException.Network("dns"),
            new AunException.Offline(),
            new AunException.Storage("keyring locked"),
            new AunException.Internal("token response: invalid json"),
            new AunException.RateLimited(2000),
            new AunException.Http(425, "too_early", "too early"),
            new AunException.Http(503, "down", "auth unavailable"),
        ];

        foreach (var err in transientErrors)
        {
            var auth = new FakeAuth { Saved = new ToolsAccount("usr_1", "staff@example.org", "Staff"), TokenError = err };
            using var session = new ToolsSession(
                ToolsEnvironment.Qa,
                auth,
                new AdminApiClient(ToolsEnvironment.Qa.AdminApi, new FakeHandler()),
                new FakeBrowser(),
                ("Signed in", "تم"));

            await session.RestoreAsync();

            Assert.Equal(SessionState.Unreachable, session.State);
            Assert.NotNull(session.Account);
            Assert.Empty(auth.SignedOut);
        }

        // Genuine auth rejection still transitions to SignedOut
        var rejectedAuth = new FakeAuth
        {
            Saved = new ToolsAccount("usr_1", "staff@example.org", "Staff"),
            TokenError = new AunException.Unauthorized(null, "invalid_grant"),
        };
        using var rejectedSession = new ToolsSession(
            ToolsEnvironment.Qa,
            rejectedAuth,
            new AdminApiClient(ToolsEnvironment.Qa.AdminApi, new FakeHandler()),
            new FakeBrowser(),
            ("Signed in", "تم"));
        await rejectedSession.RestoreAsync();
        Assert.Equal(SessionState.SignedOut, rejectedSession.State);
        Assert.Null(rejectedSession.Account);
    }

    [Fact]
    public void Http_425_ImportApiException_is_retryable()
    {
        var ex = new ImportApiException(425, "auth_unreachable", "Too early");
        Assert.True(ex.IsRetryable);
        Assert.True(ImportQueue.IsRetryable(ex));
    }

    [Fact]
    public async Task Concurrent_401s_share_429_rate_limit_outcome_and_allow_later_independent_retry()
    {
        var initialGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var initialSeen = 0;
        var refreshCalls = 0;
        var failWith429 = true;
        var currentToken = "tok-old";

        var handler = new AsyncHandler(async (req, ct) =>
        {
            var auth = req.Headers.Authorization?.Parameter;
            if (auth == "tok-old")
            {
                if (Interlocked.Increment(ref initialSeen) == 2)
                    initialGate.TrySetResult();
                if (initialSeen <= 2)
                    await initialGate.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                return FakeHandler.Json(HttpStatusCode.Unauthorized, "{\"success\":false,\"code\":\"unauthorized\",\"error\":\"Expired\"}");
            }
            return auth == "tok-new" ? TranslationsOk() : FakeHandler.Json(HttpStatusCode.Unauthorized, "{}");
        });

        var api = new ImportApiClient(
            Admin,
            _ => Task.FromResult<string?>(Volatile.Read(ref currentToken)),
            handler,
            refreshToken: async _ =>
            {
                await Task.Delay(30);
                Interlocked.Increment(ref refreshCalls);
                if (Volatile.Read(ref failWith429))
                    throw new AunException.RateLimited(3000);
                Volatile.Write(ref currentToken, "tok-new");
                return "tok-new";
            });

        var t1 = Assert.ThrowsAsync<ImportApiException>(() => api.RequestTranslationsAsync("item-1", "ar", ["en"]));
        var t2 = Assert.ThrowsAsync<ImportApiException>(() => api.RequestTranslationsAsync("item-2", "ar", ["en"]));
        var errors = await Task.WhenAll(t1, t2);

        Assert.Equal(1, refreshCalls);
        Assert.All(errors, ex =>
        {
            Assert.Equal(429, ex.Status);
            Assert.True(ex.IsRetryable);
            Assert.Equal(TimeSpan.FromSeconds(3), ex.RetryAfter);
        });

        // A later independent retry starts a new generation and is allowed to refresh again
        Volatile.Write(ref failWith429, false);
        var recovered = await api.RequestTranslationsAsync("item-3", "ar", ["en"]);
        Assert.Equal(2, refreshCalls);
        Assert.Equal("job-1", Assert.Single(recovered).JobId);
    }

    [Fact]
    public async Task Concurrent_401s_share_425_null_and_unchanged_outcomes()
    {
        async Task<(ImportApiException[] Errors, int RefreshCalls)> RunPairAsync(Func<Task<string?>> refresh)
        {
            var initialGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var initialSeen = 0;
            var refreshCalls = 0;

            var handler = new AsyncHandler(async (req, ct) =>
            {
                if (Interlocked.Increment(ref initialSeen) == 2)
                    initialGate.TrySetResult();
                await initialGate.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                return FakeHandler.Json(HttpStatusCode.Unauthorized, "{\"success\":false,\"code\":\"unauthorized\",\"error\":\"Expired\"}");
            });

            var api = new ImportApiClient(
                Admin,
                _ => Task.FromResult<string?>("tok-old"),
                handler,
                refreshToken: async _ =>
                {
                    await Task.Delay(30);
                    Interlocked.Increment(ref refreshCalls);
                    return await refresh();
                });

            var errors = await Task.WhenAll(
                Assert.ThrowsAsync<ImportApiException>(() => api.RequestTranslationsAsync("item-1", "ar", ["en"])),
                Assert.ThrowsAsync<ImportApiException>(() => api.RequestTranslationsAsync("item-2", "ar", ["en"])));
            return (errors, refreshCalls);
        }

        var (tooEarlyErrors, tooEarlyCalls) = await RunPairAsync(() => Task.FromException<string?>(new AunException.Http(425, "too_early", "retry")));
        Assert.Equal(1, tooEarlyCalls);
        Assert.All(tooEarlyErrors, ex =>
        {
            Assert.Equal(425, ex.Status);
            Assert.True(ex.IsRetryable);
        });

        var (nullErrors, nullCalls) = await RunPairAsync(() => Task.FromResult<string?>(null));
        Assert.Equal(1, nullCalls);
        Assert.All(nullErrors, ex => Assert.Equal(401, ex.Status));

        var (unchangedErrors, unchangedCalls) = await RunPairAsync(() => Task.FromResult<string?>("tok-old"));
        Assert.Equal(1, unchangedCalls);
        Assert.All(unchangedErrors, ex => Assert.Equal(401, ex.Status));
    }

    [Fact]
    public async Task CoreAuthBackend_forces_real_refresh_on_early_401_even_outside_skew_window()
    {
        var tokenRequests = new List<string>();
        var port = FreeLoopbackPort();
        var issuer = new Uri($"http://127.0.0.1:{port}");
        using var listener = new HttpListener();
        listener.Prefixes.Add(issuer.AbsoluteUri);
        listener.Start();

        using var serverCts = new CancellationTokenSource();
        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await listener.GetContextAsync().WaitAsync(serverCts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (HttpListenerException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                var body = await reader.ReadToEndAsync(serverCts.Token);
                lock (tokenRequests) tokenRequests.Add(body);

                var reply = Encoding.UTF8.GetBytes("{\"access_token\":\"tok-refreshed-2\",\"refresh_token\":\"rt-2\",\"expires_in\":3600}");
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/json";
                ctx.Response.ContentLength64 = reply.Length;
                await ctx.Response.OutputStream.WriteAsync(reply, serverCts.Token);
                ctx.Response.Close();
            }
        });

        try
        {
            var store = new MemorySecureStore();
            var futureExpiryMs = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds();
            var storedAccount = JsonSerializer.SerializeToUtf8Bytes(new
            {
                info = new
                {
                    user_id = "usr_1",
                    email = "staff@example.org",
                    display_name = "Staff",
                    avatar_url = (string?)null,
                    active_channel_id = (string?)null,
                    needs_reauth = false,
                    added_at_ms = 1_000L,
                    last_used_at_ms = 1_000L,
                },
                tokens = new
                {
                    access_token = "tok-cached-1",
                    refresh_token = "rt-1",
                    id_token = (string?)null,
                    expires_at_ms = futureExpiryMs,
                    scope = "openid profile email offline_access",
                },
            });
            store.Set("aun/auth/active", Encoding.UTF8.GetBytes("usr_1"));
            store.Set("aun/auth/account/usr_1", storedAccount);

            var env = new ToolsEnvironment("default", ToolsEnvironmentKind.Qa, issuer, "tools-test-client", Admin, new Uri("https://videos.api.example"));
            using var backend = new CoreAuthBackend(env, store);
            using var session = new ToolsSession(
                env,
                backend,
                new AdminApiClient(Admin, new FakeHandler()),
                new FakeBrowser(),
                ("Signed in", "تم"));

            // Confirm cached token is outside skew and does NOT hit /token on normal AccessTokenAsync
            Assert.Equal("tok-cached-1", await session.AccessTokenAsync());
            Assert.Empty(tokenRequests);

            var initialGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var initialSeen = 0;
            var handler = new AsyncHandler(async (req, ct) =>
            {
                var auth = req.Headers.Authorization?.Parameter;
                if (auth == "tok-cached-1")
                {
                    if (Interlocked.Increment(ref initialSeen) == 2)
                        initialGate.TrySetResult();
                    await initialGate.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                    return FakeHandler.Json(HttpStatusCode.Unauthorized, "{\"success\":false,\"code\":\"unauthorized\",\"error\":\"Early reject\"}");
                }
                if (auth == "tok-refreshed-2")
                    return TranslationsOk();
                return FakeHandler.Json(HttpStatusCode.Unauthorized, "{}");
            });

            // Wire ImportApiClient identically to ImportWorkspace
            var api = new ImportApiClient(Admin, session.AccessTokenAsync, handler, session.RefreshAccessTokenAsync);
            var results = await Task.WhenAll(
                api.RequestTranslationsAsync("item-1", "ar", ["en"]),
                api.RequestTranslationsAsync("item-2", "ar", ["en"]));

            Assert.All(results, r => Assert.Equal("job-1", Assert.Single(r).JobId));
            Assert.Single(tokenRequests);
            Assert.Contains("grant_type=refresh_token", tokenRequests[0]);
            Assert.Contains("refresh_token=rt-1", tokenRequests[0]);

            // Refreshed token is persisted with a fresh expiry, so subsequent AccessTokenAsync uses cache without hitting /token
            Assert.Equal("tok-refreshed-2", await session.AccessTokenAsync());
            Assert.Single(tokenRequests);
        }
        finally
        {
            serverCts.Cancel();
            // Close, not Stop: a Stop then a Dispose listens on the port again for a moment, and fails when another test has it
            listener.Close();
            await serverTask;
        }
    }

    private static int FreeLoopbackPort()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        return ((IPEndPoint)tcp.LocalEndpoint).Port;
    }

    private static byte[] AccountRecord(string userId, string accessToken, string refreshToken, long expiresAtMs) =>
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            info = new
            {
                user_id = userId,
                email = $"{userId}@example.org",
                display_name = userId,
                avatar_url = (string?)null,
                active_channel_id = (string?)null,
                needs_reauth = false,
                added_at_ms = 1_000L,
                last_used_at_ms = 1_000L,
            },
            tokens = new
            {
                access_token = accessToken,
                refresh_token = refreshToken,
                id_token = (string?)null,
                expires_at_ms = expiresAtMs,
                scope = "openid profile email offline_access",
            },
        });

    [Fact]
    public async Task Delayed_401_on_older_generation_reuses_its_own_outcome_without_third_refresh()
    {
        var g1BothFetched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var g1SiblingInHttp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseG1Sibling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tokenCalls = 0;
        var refreshCalls = 0;

        var handler = new AsyncHandler(async (req, ct) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.Contains("item-1b", StringComparison.Ordinal))
            {
                g1SiblingInHttp.TrySetResult();
                await releaseG1Sibling.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            }
            return FakeHandler.Json(HttpStatusCode.Unauthorized, "{\"success\":false,\"code\":\"unauthorized\",\"error\":\"Expired\"}");
        });

        var api = new ImportApiClient(
            Admin,
            _ =>
            {
                if (Interlocked.Increment(ref tokenCalls) == 2)
                    g1BothFetched.TrySetResult();
                return Task.FromResult<string?>("tok-old");
            },
            handler,
            refreshToken: _ =>
            {
                var n = Interlocked.Increment(ref refreshCalls);
                return Task.FromException<string?>(new AunException.RateLimited((ulong)(n * 1000)));
            });

        // Start two requests that share generation G1: item-1b pauses in HTTP while item-1a fails with 401 -> 429 (1s)
        var req1bTask = Assert.ThrowsAsync<ImportApiException>(() => api.RequestTranslationsAsync("item-1b", "ar", ["en"]));
        await g1SiblingInHttp.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var req1aError = await Assert.ThrowsAsync<ImportApiException>(() => api.RequestTranslationsAsync("item-1a", "ar", ["en"]));
        await g1BothFetched.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(429, req1aError.Status);
        Assert.Equal(TimeSpan.FromSeconds(1), req1aError.RetryAfter);
        Assert.Equal(1, refreshCalls);

        // A later independent request starts generation G2 and gets 429 (2s)
        var req2Error = await Assert.ThrowsAsync<ImportApiException>(() => api.RequestTranslationsAsync("item-2", "ar", ["en"]));
        Assert.Equal(429, req2Error.Status);
        Assert.Equal(TimeSpan.FromSeconds(2), req2Error.RetryAfter);
        Assert.Equal(2, refreshCalls);

        // Now G1's delayed sibling 401 arrives: it must reuse G1's 1s outcome and NEVER trigger a 3rd refresh
        releaseG1Sibling.TrySetResult();
        var req1bError = await req1bTask;
        Assert.Equal(429, req1bError.Status);
        Assert.Equal(TimeSpan.FromSeconds(1), req1bError.RetryAfter);
        Assert.Equal(2, refreshCalls);
    }

    [Fact]
    public async Task CoreAuthBackend_refresh_returns_null_during_and_after_sign_out_without_leaking_another_account()
    {
        var revokeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRevoke = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tokenStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseToken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdToken = false;
        var tokenCalls = 0;

        var port = FreeLoopbackPort();
        var issuer = new Uri($"http://127.0.0.1:{port}");
        using var listener = new HttpListener();
        listener.Prefixes.Add(issuer.AbsoluteUri);
        listener.Start();

        using var serverCts = new CancellationTokenSource();
        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await listener.GetContextAsync().WaitAsync(serverCts.Token);
                }
                catch (Exception ex) when (ex is OperationCanceledException or HttpListenerException or ObjectDisposedException)
                {
                    break;
                }

                _ = Task.Run(async () =>
                {
                    try
                    {
                        var path = ctx.Request.Url?.AbsolutePath ?? "";
                        if (path == "/token/revoke")
                        {
                            revokeStarted.TrySetResult();
                            await releaseRevoke.Task.WaitAsync(serverCts.Token);
                            ctx.Response.StatusCode = 200;
                            ctx.Response.Close();
                            return;
                        }
                        if (path == "/token")
                        {
                            Interlocked.Increment(ref tokenCalls);
                            if (Volatile.Read(ref holdToken))
                            {
                                tokenStarted.TrySetResult();
                                await releaseToken.Task.WaitAsync(serverCts.Token);
                            }
                            var reply = Encoding.UTF8.GetBytes("{\"access_token\":\"tok-refreshed\",\"refresh_token\":\"rt-new\",\"expires_in\":3600}");
                            ctx.Response.StatusCode = 200;
                            ctx.Response.ContentType = "application/json";
                            ctx.Response.ContentLength64 = reply.Length;
                            await ctx.Response.OutputStream.WriteAsync(reply, serverCts.Token);
                            ctx.Response.Close();
                            return;
                        }
                        ctx.Response.StatusCode = 404;
                        ctx.Response.Close();
                    }
                    catch
                    {
                        try { ctx.Response.Close(); } catch { }
                    }
                });
            }
        });

        try
        {
            var futureExpiryMs = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds();
            var env = new ToolsEnvironment("default", ToolsEnvironmentKind.Qa, issuer, "tools-test-client", Admin, new Uri("https://videos.api.example"));

            // Case 1: SignOutAsync is in progress while a second account (usr_2) is also stored.
            // aun-core switches active to usr_2 before /token/revoke completes; Refresh/AccessToken must return null.
            var store1 = new MemorySecureStore();
            store1.Set("aun/auth/active", Encoding.UTF8.GetBytes("usr_1"));
            store1.Set("aun/auth/account/usr_1", AccountRecord("usr_1", "tok-u1", "rt-u1", futureExpiryMs));
            store1.Set("aun/auth/account/usr_2", AccountRecord("usr_2", "tok-u2", "rt-u2", futureExpiryMs));

            using (var backend1 = new CoreAuthBackend(env, store1))
            {
                var signOutTask = backend1.SignOutAsync("usr_1");
                await revokeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.Null(await backend1.RefreshAccessTokenAsync());
                Assert.Null(await backend1.AccessTokenAsync());
                Assert.Equal(0, Volatile.Read(ref tokenCalls));

                releaseRevoke.TrySetResult();
                await signOutTask.WaitAsync(TimeSpan.FromSeconds(5));
            }

            // Case 2: RefreshAccessTokenAsync is already in flight when SignOutAsync starts -> must return null.
            Volatile.Write(ref holdToken, true);
            var store2 = new MemorySecureStore();
            store2.Set("aun/auth/active", Encoding.UTF8.GetBytes("usr_1"));
            store2.Set("aun/auth/account/usr_1", AccountRecord("usr_1", "tok-u1", "rt-u1", futureExpiryMs));
            store2.Set("aun/auth/account/usr_2", AccountRecord("usr_2", "tok-u2", "rt-u2", futureExpiryMs));

            using (var backend2 = new CoreAuthBackend(env, store2))
            {
                var refreshTask = backend2.RefreshAccessTokenAsync();
                await tokenStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

                var signOutTask2 = backend2.SignOutAsync("usr_1");
                await signOutTask2.WaitAsync(TimeSpan.FromSeconds(5));

                releaseToken.TrySetResult();
                Assert.Null(await refreshTask.WaitAsync(TimeSpan.FromSeconds(5)));
            }
        }
        finally
        {
            releaseRevoke.TrySetResult();
            releaseToken.TrySetResult();
            serverCts.Cancel();
            // Close, not Stop: a Stop then a Dispose listens on the port again for a moment, and fails when another test has it
            listener.Close();
            await serverTask;
        }
    }

    [Fact]
    public async Task CoreAuthBackend_duplicate_json_keys_surface_as_retryable_storage_error_not_argument_exception()
    {
        var store = new MemorySecureStore();
        store.Set("aun/auth/active", Encoding.UTF8.GetBytes("usr_1"));
        store.Set(
            "aun/auth/account/usr_1",
            Encoding.UTF8.GetBytes(
                "{\"info\":{\"user_id\":\"usr_1\",\"needs_reauth\":false},\"info\":{\"user_id\":\"usr_1\",\"needs_reauth\":false},\"tokens\":{\"access_token\":\"tok-1\",\"refresh_token\":\"rt-1\",\"expires_at_ms\":9999999999999}}"));

        var env = new ToolsEnvironment("default", ToolsEnvironmentKind.Qa, new Uri("https://auth.example"), "tools-test-client", Admin, new Uri("https://videos.api.example"));
        using var backend = new CoreAuthBackend(env, store);
        await Assert.ThrowsAsync<AunException.Storage>(() => backend.RefreshAccessTokenAsync());

        // Through ToolsSession + ImportApiClient, it surfaces as a retryable ImportApiException (never ArgumentException or 401 signed_out)
        using var session = new ToolsSession(
            env,
            backend,
            new AdminApiClient(Admin, new FakeHandler()),
            new FakeBrowser(),
            ("Signed in", "تم"));
        var handler = new FakeHandler
        {
            Answer = _ => FakeHandler.Json(HttpStatusCode.Unauthorized, "{\"success\":false,\"code\":\"unauthorized\",\"error\":\"Expired\"}"),
        };
        var api = new ImportApiClient(Admin, _ => Task.FromResult<string?>("tok-1"), handler, session.RefreshAccessTokenAsync);

        var ex = await Assert.ThrowsAsync<ImportApiException>(() => api.RequestTranslationsAsync("item-1", "ar", ["en"]));
        Assert.True(ex.IsRetryable);
        Assert.Equal(0, ex.Status);
        Assert.IsType<AunException.Storage>(ex.InnerException);
    }

    [Fact]
    public async Task Delayed_G1_sibling_keeps_G1_429_outcome_even_after_G2_rotates_successfully()
    {
        var g1SiblingInHttp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseG1Sibling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshCalls = 0;

        var handler = new AsyncHandler(async (req, ct) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var auth = req.Headers.Authorization?.Parameter;
            if (path.Contains("item-1b", StringComparison.Ordinal))
            {
                g1SiblingInHttp.TrySetResult();
                await releaseG1Sibling.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                return FakeHandler.Json(HttpStatusCode.Unauthorized, "{\"success\":false,\"code\":\"unauthorized\",\"error\":\"Expired\"}");
            }
            if (auth == "tok-fresh-2") return TranslationsOk();
            return FakeHandler.Json(HttpStatusCode.Unauthorized, "{\"success\":false,\"code\":\"unauthorized\",\"error\":\"Expired\"}");
        });

        var api = new ImportApiClient(
            Admin,
            _ => Task.FromResult<string?>("tok-old-1"),
            handler,
            refreshToken: _ =>
            {
                var n = Interlocked.Increment(ref refreshCalls);
                return n == 1
                    ? Task.FromException<string?>(new AunException.RateLimited(1000))
                    : Task.FromResult<string?>("tok-fresh-2");
            });

        // Start G1 sibling paused in HTTP while G1 primary hits 401 -> 429 (1s)
        var req1bTask = Assert.ThrowsAsync<ImportApiException>(() => api.RequestTranslationsAsync("item-1b", "ar", ["en"]));
        await g1SiblingInHttp.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var req1aErr = await Assert.ThrowsAsync<ImportApiException>(() => api.RequestTranslationsAsync("item-1a", "ar", ["en"]));
        Assert.Equal(429, req1aErr.Status);
        Assert.Equal(TimeSpan.FromSeconds(1), req1aErr.RetryAfter);

        // Later G2 rotates successfully to tok-fresh-2
        var ok = await api.RequestTranslationsAsync("item-2", "ar", ["en"]);
        Assert.Equal("job-1", Assert.Single(ok).JobId);
        Assert.Equal(2, refreshCalls);

        // Delayed G1 sibling 401 must still receive G1's 429 (1s) instead of silently replaying with G2's bearer
        releaseG1Sibling.TrySetResult();
        var req1bErr = await req1bTask;
        Assert.Equal(429, req1bErr.Status);
        Assert.Equal(TimeSpan.FromSeconds(1), req1bErr.RetryAfter);
        Assert.Equal(2, refreshCalls);
    }

    [Fact]
    public async Task Overlapping_token_read_during_inflight_refresh_joins_same_generation()
    {
        var tokenReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecondRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var g1FirstUnauthorized = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tokenCalls = 0;
        var refreshCalls = 0;

        var handler = new AsyncHandler(async (req, ct) =>
        {
            if (req.RequestUri!.AbsolutePath.Contains("item-1", StringComparison.Ordinal))
            {
                // Ensure item-2 is currently holding _tokenGate inside _token before we return 401
                await tokenReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                g1FirstUnauthorized.TrySetResult();
            }
            return FakeHandler.Json(HttpStatusCode.Unauthorized, "{\"success\":false,\"code\":\"unauthorized\",\"error\":\"Expired\"}");
        });

        var api = new ImportApiClient(
            Admin,
            async ct =>
            {
                var n = Interlocked.Increment(ref tokenCalls);
                if (n == 2)
                {
                    tokenReadStarted.TrySetResult();
                    await releaseSecondRead.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                }
                return "tok-old-1";
            },
            handler,
            refreshToken: _ =>
            {
                Interlocked.Increment(ref refreshCalls);
                return Task.FromException<string?>(new AunException.RateLimited(5000));
            });

        var req1Task = Assert.ThrowsAsync<ImportApiException>(() => api.RequestTranslationsAsync("item-1", "ar", ["en"]));
        var req2Task = Assert.ThrowsAsync<ImportApiException>(() => api.RequestTranslationsAsync("item-2", "ar", ["en"]));

        // Wait until item-1 has received 401 and installed G1.RefreshTask (blocked on _tokenGate held by item-2)
        await g1FirstUnauthorized.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(50);
        releaseSecondRead.TrySetResult();

        var err1 = await req1Task;
        var err2 = await req2Task;
        Assert.Equal(429, err1.Status);
        Assert.Equal(429, err2.Status);
        Assert.Equal(1, refreshCalls);
    }

    [Fact]
    public async Task Observed_sign_out_invalidates_cached_refresh_outcome_for_delayed_sibling()
    {
        var g1SiblingInHttp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseG1Sibling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var signedOut = false;
        var replayedWithFreshAfterSignOut = false;

        var handler = new AsyncHandler(async (req, ct) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var auth = req.Headers.Authorization?.Parameter;
            if (path.Contains("item-1b", StringComparison.Ordinal))
            {
                if (auth == "tok-fresh-2")
                {
                    replayedWithFreshAfterSignOut = true;
                    return TranslationsOk();
                }
                g1SiblingInHttp.TrySetResult();
                await releaseG1Sibling.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                return FakeHandler.Json(HttpStatusCode.Unauthorized, "{\"success\":false,\"code\":\"unauthorized\",\"error\":\"Expired\"}");
            }
            return auth == "tok-fresh-2"
                ? TranslationsOk()
                : FakeHandler.Json(HttpStatusCode.Unauthorized, "{\"success\":false,\"code\":\"unauthorized\",\"error\":\"Expired\"}");
        });

        var api = new ImportApiClient(
            Admin,
            _ => Task.FromResult<string?>(signedOut ? null : "tok-old-1"),
            handler,
            refreshToken: _ => Task.FromResult<string?>(signedOut ? null : "tok-fresh-2"));

        // Start delayed G1 sibling while G1 primary refreshes tok-old-1 -> tok-fresh-2
        var req1bTask = Assert.ThrowsAsync<ImportApiException>(() => api.RequestTranslationsAsync("item-1b", "ar", ["en"]));
        await g1SiblingInHttp.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var ok = await api.RequestTranslationsAsync("item-1a", "ar", ["en"]);
        Assert.Equal("job-1", Assert.Single(ok).JobId);

        // Now user signs out and another call observes null -> 401 signed_out
        signedOut = true;
        var signOutErr = await Assert.ThrowsAsync<ImportApiException>(() => api.RequestTranslationsAsync("item-2", "ar", ["en"]));
        Assert.Equal(401, signOutErr.Status);
        Assert.Equal("signed_out", signOutErr.Code);

        // Delayed G1 sibling must NOT replay with cached tok-fresh-2 after sign-out
        releaseG1Sibling.TrySetResult();
        var req1bErr = await req1bTask;
        Assert.Equal(401, req1bErr.Status);
        Assert.False(replayedWithFreshAfterSignOut);
    }

    [Fact]
    public async Task Delayed_G1_sibling_uses_latest_G3_bearer_after_two_successful_rotations()
    {
        var g1SiblingInHttp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseG1Sibling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshCalls = 0;

        var handler = new AsyncHandler(async (req, ct) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var auth = req.Headers.Authorization?.Parameter;
            if (path.Contains("item-1b", StringComparison.Ordinal) && auth == "tok-1")
            {
                g1SiblingInHttp.TrySetResult();
                await releaseG1Sibling.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                return FakeHandler.Json(HttpStatusCode.Unauthorized, "{\"success\":false,\"code\":\"unauthorized\",\"error\":\"Expired\"}");
            }
            if (path.Contains("item-1a", StringComparison.Ordinal) && auth == "tok-2")
                return TranslationsOk();
            if (auth == "tok-3")
                return TranslationsOk();
            return FakeHandler.Json(HttpStatusCode.Unauthorized, "{\"success\":false,\"code\":\"unauthorized\",\"error\":\"Expired\"}");
        });

        var currentToken = "tok-1";
        var api = new ImportApiClient(
            Admin,
            _ => Task.FromResult<string?>(currentToken),
            handler,
            refreshToken: _ =>
            {
                var n = Interlocked.Increment(ref refreshCalls);
                currentToken = n == 1 ? "tok-2" : "tok-3";
                return Task.FromResult<string?>(currentToken);
            });

        // Start delayed G1 sibling (tok-1) while G1 primary rotates tok-1 -> tok-2
        var req1bTask = api.RequestTranslationsAsync("item-1b", "ar", ["en"]);
        await g1SiblingInHttp.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var ok1a = await api.RequestTranslationsAsync("item-1a", "ar", ["en"]);
        Assert.Equal("job-1", Assert.Single(ok1a).JobId);
        Assert.Equal(1, refreshCalls);

        // Next request gets tok-2 (G2), server rejects tok-2 -> rotates tok-2 -> tok-3 (G3)
        var ok2 = await api.RequestTranslationsAsync("item-2", "ar", ["en"]);
        Assert.Equal("job-1", Assert.Single(ok2).JobId);
        Assert.Equal(2, refreshCalls);

        // Delayed G1 sibling gets 401 on tok-1; its cached refresh succeeded, so it must retry with latest tok-3 (not stale tok-2)
        releaseG1Sibling.TrySetResult();
        var ok1b = await req1bTask;
        Assert.Equal("job-1", Assert.Single(ok1b).JobId);
        Assert.Equal(2, refreshCalls);
    }

    [Fact]
    public async Task CoreAuthBackend_refresh_fault_after_sign_out_returns_null_instead_of_throwing()
    {
        var tokenStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTokenFault = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var port = FreeLoopbackPort();
        var issuer = new Uri($"http://127.0.0.1:{port}");
        using var listener = new HttpListener();
        listener.Prefixes.Add(issuer.AbsoluteUri);
        listener.Start();

        using var serverCts = new CancellationTokenSource();
        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await listener.GetContextAsync().WaitAsync(serverCts.Token);
                }
                catch (Exception ex) when (ex is OperationCanceledException or HttpListenerException or ObjectDisposedException)
                {
                    break;
                }

                _ = Task.Run(async () =>
                {
                    try
                    {
                        var path = ctx.Request.Url?.AbsolutePath ?? "";
                        if (path == "/token/revoke")
                        {
                            ctx.Response.StatusCode = 200;
                            ctx.Response.Close();
                            return;
                        }
                        if (path == "/token")
                        {
                            tokenStarted.TrySetResult();
                            await releaseTokenFault.Task.WaitAsync(serverCts.Token);
                            var body = Encoding.UTF8.GetBytes("{\"error\":\"server_error\"}");
                            ctx.Response.StatusCode = 500;
                            ctx.Response.ContentType = "application/json";
                            ctx.Response.ContentLength64 = body.Length;
                            await ctx.Response.OutputStream.WriteAsync(body, serverCts.Token);
                            ctx.Response.Close();
                            return;
                        }
                        ctx.Response.StatusCode = 404;
                        ctx.Response.Close();
                    }
                    catch { }
                });
            }
        });

        try
        {
            var store = new MemorySecureStore();
            var futureExpiryMs = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds();
            store.Set("aun/auth/active", Encoding.UTF8.GetBytes("usr_1"));
            store.Set("aun/auth/account/usr_1", AccountRecord("usr_1", "tok-1", "rt-1", futureExpiryMs));

            var env = new ToolsEnvironment("default", ToolsEnvironmentKind.Qa, issuer, "tools-test-client", Admin, new Uri("https://videos.api.example"));
            using var backend = new CoreAuthBackend(env, store);

            var refreshTask = backend.RefreshAccessTokenAsync();
            await tokenStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await backend.SignOutAsync("usr_1");
            releaseTokenFault.TrySetResult();

            // Must return null cleanly rather than throwing the post-sign-out HTTP 500 error
            Assert.Null(await refreshTask);
        }
        finally
        {
            serverCts.Cancel();
            // Close, not Stop: a Stop then a Dispose listens on the port again for a moment, and fails when another test has it
            listener.Close();
            await serverTask;
        }
    }

    [Fact]
    public async Task TranslateStep_retries_transient_token_refresh_failure_instead_of_failing_signed_out()
    {
        var dir = Path.Combine(Path.GetTempPath(), "aun-tools-refresh-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var auth = new FakeAuth
            {
                Saved = new ToolsAccount("usr_1", "staff@example.org", "Staff"),
                TokenError = new AunException.Storage("IOException: The process cannot access the file because it is being used by another process"),
            };
            using var session = new ToolsSession(
                ToolsEnvironment.Qa,
                auth,
                new AdminApiClient(ToolsEnvironment.Qa.AdminApi, new FakeHandler()),
                new FakeBrowser(),
                ("Signed in", "تم"));

            var handler = new FakeHandler { Answer = _ => TranslationsOk("en") };
            var api = new ImportApiClient(Admin, _ => session.AccessTokenAsync(), handler);

            var reports = new List<string>();
            var sink = new RecordingSink(reports);
            var time = new MutableTime(new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.Zero));
            using var queue = new ImportQueue(
                Path.Combine(dir, "queue.json"),
                [new TranslateStep(api, time)],
                sink,
                backoff: _ => TimeSpan.FromSeconds(5),
                time: time);

            var item = MakeTranslateReadyItem(dir, "clip-1.mp4", "srv-1");
            queue.Add([item]);

            Assert.Equal(1, queue.Pump());
            await WaitUntilAsync(() => !queue.HasRunningSteps);

            var step = item.Steps.Single(s => s.Kind == ImportStepKind.Translate);
            Assert.Equal(StepStatus.Pending, step.Status);
            Assert.True(step.Retryable);
            Assert.NotEqual("signed_out", step.LastErrorCode);
            Assert.Empty(reports);

            // Transient storage error clears; next retry succeeds
            auth.TokenError = null;
            time.Advance(TimeSpan.FromSeconds(6));
            Assert.Equal(1, queue.Pump());
            await WaitUntilAsync(() => !queue.HasRunningSteps);

            Assert.Equal(StepStatus.Done, step.Status);
            Assert.Empty(reports);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static QueueItem MakeTranslateReadyItem(string dir, string name, string serverItemId)
    {
        var path = Path.Combine(dir, name);
        File.WriteAllBytes(path, [1, 2, 3]);
        var video = new ScannedVideo(path, 3, 0, "video/mp4", [], null, null, null, new ImportMetadata { FallbackTitle = name }, []);
        var item = QueueItem.For(video, "b1", "ch1", new DateTimeOffset(2026, 12, 11, 9, 55, 0, TimeSpan.Zero), translate: true);
        item.ServerItemId = serverItemId;
        item.Transcript = new TranscriptState { Sent = true, Language = "ar", SentAt = new DateTimeOffset(2026, 12, 11, 9, 55, 0, TimeSpan.Zero) };
        foreach (var s in item.Steps)
            s.Status = s.Kind == ImportStepKind.Translate ? StepStatus.Pending : StepStatus.Done;
        return item;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Timed out waiting for queue step");
            await Task.Delay(10);
        }
    }

    private sealed class RecordingSink(List<string> messages) : IImportFailureSink
    {
        public Task ItemFailedAsync(QueueItem item, StepState step, Exception error, string reference, CancellationToken ct)
        {
            messages.Add($"Import {step.Kind} failed: {ImportQueue.Describe(error)}");
            return Task.CompletedTask;
        }
    }

    private sealed class MutableTime(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }
}
