using System.Net;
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
            var writer = Task.Run(() =>
            {
                var i = 0;
                while (!cts.IsCancellationRequested)
                    AtomicFile.WriteBytes(path, (i++ & 1) == 0 ? payloadB : payloadA);
            });
            var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
            {
                while (!cts.IsCancellationRequested)
                {
                    var bytes = File.ReadAllBytes(path);
                    Assert.Equal(4096, bytes.Length);
                    var first = bytes[0];
                    Assert.True(first is 0xAA or 0xBB);
                    Assert.All(bytes, b => Assert.Equal(first, b));
                }
            })).ToArray();

            await Task.WhenAll(readers.Prepend(writer));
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
            if (err is AunException.RateLimited)
                Assert.Equal(TimeSpan.FromSeconds(3), ex.RetryAfter);
        }

        // Genuine sign-out (null or Unauthorized) still produces non-retryable 401 signed_out
        auth.TokenError = new AunException.Unauthorized("invalid_grant");
        var unauth = await Assert.ThrowsAsync<ImportApiException>(() => api.RequestTranslationsAsync("item-1", "ar", ["en"]));
        Assert.Equal(401, unauth.Status);
        Assert.Equal("signed_out", unauth.Code);
        Assert.False(unauth.IsRetryable);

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
            new AunException.RateLimited(2000),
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
