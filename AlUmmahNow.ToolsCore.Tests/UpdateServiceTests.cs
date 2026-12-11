using System.Net;
using System.Security.Cryptography;
using System.Text;
using AlUmmahNow.ToolsCore.Updates;
using Xunit;

namespace AlUmmahNow.ToolsCore.Tests;

/// <summary>
/// Tools update checks (wiki AUN-APP-UPDATES §5.3): download, every redirect hop checked, SHA-256 checked, fail closed
/// with a report, never a restart while work runs. The signature rules themselves are aun-core's and tested there.
/// </summary>
public sealed class UpdateServiceTests : IDisposable
{
    private const string DisabledAnswer = """{"update":{"enabled":false,"status":"ok","latestVersion":null,"action":"none"}}""";
    private const string CurrentAnswer = """{"update":{"enabled":true,"status":"ok","latestVersion":"2026.11.22","action":"none"}}""";
    private const string Tag = "v2026.11.23";
    private const string ManifestUrl = "https://github.com/Al-Ummah-Now/AlUmmahNowTools/releases/download/v2026.11.23/app-release.json";
    private const string PackageUrl = "https://github.com/Al-Ummah-Now/AlUmmahNowTools/releases/download/v2026.11.23/full.nupkg";
    private const string AssetUrl = "https://release-assets.githubusercontent.com/asset/1";
    private static readonly byte[] Package = Encoding.UTF8.GetBytes("velopack package bytes");

    private readonly string _dir = Directory.CreateTempSubdirectory("tools-updates-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private sealed class FakeCore : IUpdateCore
    {
        public CorePrompt Prompt = new("Notice", "2026.11.23", "Faster.", "أسرع.", null, null, "install", "https://github.com/Al-Ummah-Now/AlUmmahNowTools/releases/tag/v2026.11.23", ManifestUrl, Tag, 6);
        public string Sha = Convert.ToHexStringLower(SHA256.HashData(Package));
        public ulong Size = (ulong)Package.Length;
        public string? Refuse;
        public CoreArtifact[]? CustomArtifacts;
        public readonly List<string> Dismissed = new();
        public CorePrompt ApplyAnswer(string updateJson, bool? deviceHasUpdate) => Prompt;
        public CoreRelease VerifyManifest(byte[] manifest, string signature, string tag)
        {
            if (Refuse is not null) throw new UpdateVerificationException(Refuse);
            Assert.Equal(Tag, tag);
            Verified++;
            var artifacts = CustomArtifacts ?? new[] { new CoreArtifact("tools", "windows", "x64", "velopack-full", PackageUrl, Sha, Size) };
            return new CoreRelease("2026.11.23", Tag, "Faster.", "أسرع.", artifacts);
        }
        public bool AllowedDownloadUrl(string url) => url.StartsWith("https://github.com/Al-Ummah-Now/AlUmmahNowTools/releases/download/", StringComparison.Ordinal) || url.StartsWith("https://release-assets.githubusercontent.com/", StringComparison.Ordinal);
        public void Dismiss(string version) => Dismissed.Add(version);
        public bool? AutoInstall { get; set; }
        public void MarkChecked(long atMs) => LastCheckMs = atMs;
        public long? LastCheckMs { get; private set; }
        public string OfflinePromptKind() => "None";
        public int Verified;
        public string StateJson() => $"{{\"verified\":{Verified}}}";
    }

    private sealed class FakeInstaller : IUpdateInstaller
    {
        public string ArtifactKind { get; set; } = "velopack-full";
        public bool CanSelfUpdate { get; set; } = true;
        public string? Staged;
        public CoreArtifact? StagedArtifact;
        public int Restarts;
        public Task StageAsync(string packagePath, CoreRelease release, CoreArtifact artifact, CancellationToken cancel)
        {
            OnHandOver?.Invoke();
            if (Broken is not null) return Task.FromException(Broken);
            Staged = packagePath;
            StagedArtifact = artifact;
            return Task.CompletedTask;
        }
        public Exception? Broken;
        public string? Bad;
        public int Discarded;
        public void VerifyStaged()
        {
            OnVerify?.Invoke();
            if (Bad is not null) throw new UpdateVerificationException(Bad);
        }
        public void Discard() => Discarded++;
        public int Exits;
        public Action? OnHandOver;
        public void ApplyOnExit()
        {
            OnHandOver?.Invoke();
            Exits++;
        }
        public Action? OnVerify;
        public Exception? RestartFails;
        public void ApplyAndRestart()
        {
            OnHandOver?.Invoke();
            if (RestartFails is not null) throw RestartFails;
            Interlocked.Increment(ref Restarts);
        }
    }

    private sealed class FakeHttp : HttpMessageHandler
    {
        public readonly Dictionary<string, Func<HttpResponseMessage>> Routes = new();
        public readonly List<string> Calls = new();
        public string? Reported;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            Calls.Add(url);
            if (url.EndsWith("/api/v1/app-config/update-failure", StringComparison.Ordinal))
            {
                Reported = await request.Content!.ReadAsStringAsync(cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            }
            if (url.Contains("/api/v1/app-config?", StringComparison.Ordinal)) return Routes.TryGetValue("config", out var c) ? c() : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"update\":{\"enabled\":true,\"action\":\"install\",\"tag\":\"v2026.11.23\"}}") };
            return Routes.TryGetValue(url, out var r) ? r() : new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private static HttpResponseMessage Json(string json) => Ok(Encoding.UTF8.GetBytes(json));
    private static HttpResponseMessage Ok(byte[] body) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
    private static HttpResponseMessage Redirect(string to)
    {
        var r = new HttpResponseMessage(HttpStatusCode.Found);
        r.Headers.Location = new Uri(to);
        return r;
    }

    private (UpdateService, FakeCore, FakeInstaller, FakeHttp) Make(bool busy = false, bool rootKey = true, Func<bool>? otherCopy = null)
    {
        var core = new FakeCore();
        var installer = new FakeInstaller();
        var http = new FakeHttp();
        http.Routes[ManifestUrl] = () => Ok(Encoding.UTF8.GetBytes("{}"));
        http.Routes[ManifestUrl + ".sig"] = () => Ok(Encoding.UTF8.GetBytes("{\"signatures\":[]}"));
        http.Routes[PackageUrl] = () => Redirect(AssetUrl);
        http.Routes[AssetUrl] = () => Ok(Package);
        var service = new UpdateService(http, () => new Uri("https://videos.api.alummahnow.net"), core, installer, Path.Combine(_dir, "updates.json"), Path.Combine(_dir, "dl"), "2026.11.22", "windows", "x64", () => busy, rootKey, otherCopy: otherCopy);
        return (service, core, installer, http);
    }

    [Fact]
    public async Task Manual_check_publishes_checking_then_up_to_date_and_limits_repeat_requests()
    {
        var (service, core, _, http) = Make();
        core.Prompt = core.Prompt with { Kind = "None", Action = "none" };
        http.Routes["config"] = () => Json(CurrentAnswer);
        var checking = new List<bool>();
        service.Changed += _ => checking.Add(service.IsChecking);
        Assert.True(await service.CheckNowAsync());
        Assert.True(await service.CheckNowAsync());
        Assert.Single(http.Calls);
        Assert.True(checking[0]);
        Assert.False(checking[^1]);
        Assert.True(service.CheckedSuccessfully);
        Assert.True(service.IsUpToDate);
        Assert.NotNull(service.LastChecked);
        Assert.Equal(UpdateStage.Hidden, service.SettingsView.Stage);
    }

    [Fact]
    public async Task A_disabled_feed_clears_up_to_date_keeps_the_last_success_and_can_retry_immediately()
    {
        var (service, core, _, http) = Make();
        core.Prompt = core.Prompt with { Kind = "None", Action = "none" };
        http.Routes["config"] = () => Json(CurrentAnswer);
        Assert.True(await service.CheckAsync(userAsked: false));
        var lastSuccess = service.LastChecked;

        http.Routes["config"] = () => Json(DisabledAnswer);
        Assert.False(await service.CheckNowAsync());
        Assert.Equal(UpdateFailure.Disabled, service.Failure);
        Assert.False(service.CheckedSuccessfully);
        Assert.False(service.IsUpToDate);
        Assert.Equal(lastSuccess, service.LastChecked);

        http.Routes["config"] = () => Json(CurrentAnswer);
        Assert.True(await service.CheckNowAsync());
        Assert.Null(service.Failure);
        Assert.True(service.IsUpToDate);
        Assert.Equal(3, http.Calls.Count);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"update":{}}""")]
    [InlineData("""{"update":{"enabled":true,"latestVersion":"bad"}}""")]
    public async Task An_invalid_answer_is_a_failed_check(string answer)
    {
        var (service, _, _, http) = Make();
        http.Routes["config"] = () => Json(answer);
        Assert.False(await service.CheckNowAsync());
        Assert.Equal(UpdateFailure.Server, service.Failure);
        Assert.False(service.IsUpToDate);
        Assert.Null(service.LastChecked);
    }

    [Fact]
    public async Task Cached_check_time_does_not_skip_the_feed_and_an_empty_index_does_not_prove_the_app_is_current()
    {
        var path = Path.Combine(_dir, "updates.json");
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(new { lastCheckMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), autoInstall = false }));
        using var core = CoreUpdateChecker.Load("2026.11.30", path);
        var http = new FakeHttp();
        http.Routes["config"] = () => Json("""{"update":{"enabled":true,"status":"ok","latestVersion":null,"action":"none"}}""");
        using var service = new UpdateService(http, () => new Uri("https://videos.api.example.com"), core, new FakeInstaller(), path, _dir,
            "2026.11.30", "windows", "x64", () => false, true);

        Assert.NotNull(service.LastChecked);
        Assert.False(service.IsUpToDate);
        Assert.True(await service.CheckNowAsync());
        Assert.Single(http.Calls);
        Assert.False(service.IsUpToDate);
        Assert.False(service.AutoInstall);
    }

    [Fact]
    public async Task An_invalid_key_list_is_a_verification_error_even_with_trusted_keys_on_disk()
    {
        var path = Path.Combine(_dir, "updates.json");
        using (var first = CoreUpdateChecker.Load("2026.11.22", path))
        {
            first.ApplyAnswer("""{"enabled":true,"status":"required","minimumVersion":"2026.11.23","action":"none"}""", null);
            File.WriteAllText(path, first.StateJson());
        }
        using var core = CoreUpdateChecker.Load("2026.11.22", path);
        var http = new FakeHttp();
        http.Routes["config"] = () => Json(System.Text.Json.JsonSerializer.Serialize(new
        {
            update = new
            {
                enabled = true, status = "ok", latestVersion = "2026.11.22", action = "none",
                keys = new { list = ToolsUpdateKeys.BundledKeyList + " ", sig = ToolsUpdateKeys.BundledKeyListSig },
            },
        }));
        using var service = new UpdateService(http, () => new Uri("https://videos.api.example.com"), core, new FakeInstaller(), path, _dir,
            "2026.11.22", "windows", "x64", () => false, true);

        Assert.False(await service.CheckNowAsync());
        Assert.Equal(UpdateFailure.Verification, service.Failure);
        Assert.False(service.IsUpToDate);
        Assert.Null(service.LastChecked);
        Assert.Contains("\"serial\":1", core.StateJson());
        Assert.Equal(UpdateStage.RequiredSoon, service.SettingsView.Stage);

        http.Routes["config"] = () => Json(CurrentAnswer);
        Assert.True(await service.CheckNowAsync());
        Assert.True(service.IsUpToDate);
    }

    [Fact]
    public async Task Manual_check_reports_server_errors_and_can_retry()
    {
        var (service, core, _, http) = Make();
        http.Routes["config"] = () => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        Assert.False(await service.CheckNowAsync());
        Assert.Equal(UpdateFailure.Server, service.Failure);
        Assert.Null(service.LastChecked);

        http.Routes.Remove("config");
        core.Refuse = "bad_signature";
        Assert.False(await service.CheckNowAsync());
        Assert.Equal(UpdateFailure.Verification, service.Failure);
        Assert.False(service.CheckedSuccessfully);
        Assert.False(service.IsUpToDate);
        Assert.Null(service.LastChecked);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Automatic_updates_off_requires_explicit_download_and_keeps_forced_screen(bool forced)
    {
        var (service, core, installer, http) = Make(busy: true);
        service.AutoInstall = false;
        if (forced) core.Prompt = core.Prompt with { Kind = "Forced" };

        await service.CheckNowAsync();
        Assert.Equal(forced ? UpdateStage.Forced : UpdateStage.Available, service.SettingsView.Stage);
        Assert.DoesNotContain(PackageUrl, http.Calls);
        Assert.Null(installer.Staged);
        Assert.False(service.OnExit());

        await service.UpdateNowAsync();
        Assert.Equal(UpdateStage.Ready, service.SettingsView.Stage);
        Assert.Equal(forced, service.SettingsView.Required);
        Assert.False(await service.RestartNowAsync());
        Assert.Equal(0, installer.Restarts);
    }

    [Fact]
    public async Task Waits_while_another_copy_runs_from_the_same_install()
    {
        var other = true;
        var (service, _, installer, http) = Make(otherCopy: () => other);
        await service.CheckAsync(userAsked: true);
        Assert.Equal(UpdateStage.Ready, service.View.Stage);
        Assert.True(service.OtherCopyRunning);
        Assert.False(await service.RestartNowAsync());
        service.OnExit();
        Assert.Equal((0, 0), (installer.Restarts, installer.Exits));
        // Still offered, and nothing to report
        Assert.Equal(UpdateStage.Ready, service.View.Stage);
        Assert.Null(http.Reported);
        other = false;
        service.OnExit();
        Assert.Equal((0, 1), (installer.Restarts, installer.Exits));
    }

    [Fact]
    public async Task A_copy_started_while_the_file_is_checked_again_holds_the_update_back()
    {
        var asked = 0;
        var (service, _, installer, _) = Make(otherCopy: () => ++asked > 1);
        await service.CheckAsync(userAsked: true);
        Assert.False(await service.RestartNowAsync());
        Assert.Equal(2, asked);
        Assert.Equal(0, installer.Restarts);
        asked = 0;
        service.OnExit();
        Assert.Equal(0, installer.Exits);
    }

    [Fact]
    public async Task An_exit_held_back_by_a_copy_started_during_the_check_can_install_later()
    {
        var copies = new Queue<bool>(new[] { false, true });
        var (service, _, installer, _) = Make(otherCopy: () => copies.Count > 0 && copies.Dequeue());
        await service.CheckAsync(userAsked: true);
        service.OnExit();
        Assert.Equal(0, installer.Exits);
        service.OnExit();
        Assert.Equal(1, installer.Exits);
        // Handed over once, whatever asks again
        service.OnExit();
        Assert.False(await service.RestartNowAsync());
        Assert.Equal((0, 1), (installer.Restarts, installer.Exits));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Restart_now_quits_and_the_end_starts_the_updater(bool quits)
    {
        var (first, core, installer, http) = Make();
        first.Dispose();
        UpdateService? service = null;
        var startedBefore = -1;
        service = new UpdateService(http, () => new Uri("https://videos.api.example.com"), core, installer, Path.Combine(_dir, "updates.json"), Path.Combine(_dir, "dl"), "2026.11.22", "windows", "x64", () => false, true, quit: () =>
        {
            // The work is stopped here: nothing was handed over yet
            startedBefore = installer.Restarts + installer.Exits;
            if (quits) service!.OnExit();
            return Task.FromResult(quits);
        });
        await service.CheckAsync(userAsked: true);
        Assert.Equal(quits, await service.RestartNowAsync());
        Assert.Equal((0, quits ? 1 : 0, 0), (startedBefore, installer.Restarts, installer.Exits));
        if (quits) return;
        // The quit did not come about: the app goes on, and closing it later installs without starting it again
        service.OnExit();
        Assert.Equal((0, 1), (installer.Restarts, installer.Exits));
    }

    [Fact]
    public async Task A_restart_held_back_during_the_check_can_be_asked_for_again()
    {
        var copies = new Queue<bool>(new[] { false, true });
        var (service, _, installer, _) = Make(otherCopy: () => copies.Count > 0 && copies.Dequeue());
        await service.CheckAsync(userAsked: true);
        Assert.False(await service.RestartNowAsync());
        Assert.True(await service.RestartNowAsync());
        Assert.Equal(1, installer.Restarts);
    }

    [Fact]
    public async Task Restart_now_pressed_twice_hands_over_once()
    {
        var (service, _, installer, _) = Make();
        await service.CheckAsync(userAsked: true);
        // The first press is still checking the file when the second comes
        var checking = new SemaphoreSlim(0);
        using var goOn = new ManualResetEventSlim();
        installer.OnVerify = () => { checking.Release(); goOn.Wait(TimeSpan.FromSeconds(20)); };
        var first = Task.Run(() => service.RestartNowAsync());
        Assert.True(await checking.WaitAsync(TimeSpan.FromSeconds(20)));
        var second = Task.Run(() => service.RestartNowAsync());
        // Refused at once, or (wrongly) checking the file too
        await Task.WhenAny(second, checking.WaitAsync(TimeSpan.FromSeconds(20)));
        // The app closing meanwhile does not hand over a second time either
        var exit = Task.Run(service.OnExit);
        await Task.Delay(200);
        Assert.False(exit.IsCompleted);
        goOn.Set();
        Assert.True(await first);
        Assert.False(await second);
        await exit;
        Assert.Equal((1, 0), (installer.Restarts, installer.Exits));
    }

    [Fact]
    public async Task The_app_closing_while_Restart_now_checks_the_file_still_hands_over()
    {
        var (first, core, installer, http) = Make();
        first.Dispose();
        var quit = new TaskCompletionSource<bool>();
        var service = new UpdateService(http, () => new Uri("https://videos.api.example.com"), core, installer, Path.Combine(_dir, "updates.json"), Path.Combine(_dir, "dl"), "2026.11.22", "windows", "x64", () => false, true, quit: () => quit.Task);
        await service.CheckAsync(userAsked: true);
        var checking = new SemaphoreSlim(0);
        using var goOn = new ManualResetEventSlim();
        installer.OnVerify = () => { checking.Release(); goOn.Wait(TimeSpan.FromSeconds(20)); };
        var restart = Task.Run(() => service.RestartNowAsync());
        Assert.True(await checking.WaitAsync(TimeSpan.FromSeconds(20)));
        // The window was closed: its quit has stopped the work, and hands over
        var exit = Task.Run(service.OnExit);
        await Task.Delay(200);
        Assert.False(exit.IsCompleted);
        goOn.Set();
        Assert.True(await exit);
        quit.SetResult(true);
        Assert.True(await restart);
        Assert.True(service.RestartAsked);
        Assert.Equal((1, 0), (installer.Restarts, installer.Exits));
    }

    [Fact]
    public async Task The_app_closing_while_a_Restart_now_that_is_refused_checks_the_file_installs_without_starting_again()
    {
        var (first, core, installer, http) = Make();
        first.Dispose();
        for (var round = 0; round < 20; round++)
        {
            var busy = false;
            var service = new UpdateService(http, () => new Uri("https://videos.api.example.com"), core, installer, Path.Combine(_dir, "updates.json"), Path.Combine(_dir, "dl"), "2026.11.22", "windows", "x64", () => busy, true, quit: () => throw new InvalidOperationException("no quit"));
            await service.CheckAsync(userAsked: true);
            var checking = new SemaphoreSlim(0);
            using var goOn = new ManualResetEventSlim();
            installer.OnVerify = () => { checking.Release(); goOn.Wait(TimeSpan.FromSeconds(20)); };
            var restart = Task.Run(() => service.RestartNowAsync());
            Assert.True(await checking.WaitAsync(TimeSpan.FromSeconds(20)));
            var exit = Task.Run(service.OnExit);
            // Work started during the check: Restart now is refused
            busy = true;
            await Task.Delay(20);
            goOn.Set();
            Assert.False(await restart);
            Assert.True(await exit);
            Assert.False(service.RestartAsked);
            Assert.Equal((0, round + 1), (installer.Restarts, installer.Exits));
            installer.OnVerify = null;
        }
    }

    [Fact]
    public async Task An_updater_that_does_not_start_can_be_tried_again()
    {
        var (service, _, installer, _) = Make();
        await service.CheckAsync(userAsked: true);
        installer.RestartFails = new IOException("x");
        await Assert.ThrowsAsync<IOException>(() => service.RestartNowAsync());
        installer.RestartFails = null;
        Assert.True(await service.RestartNowAsync());
        Assert.Equal(1, installer.Restarts);
    }

    [Fact]
    public async Task The_states_temporary_file_is_this_processs_own()
    {
        var (service, _, _, _) = Make();
        // Another copy's, which this one could not write
        Directory.CreateDirectory(Path.Combine(_dir, "updates.json.tmp"));
        await service.CheckAsync(userAsked: true);
        Assert.True(File.Exists(Path.Combine(_dir, "updates.json")));
    }

    [Fact]
    public async Task Installs_automatically_after_verifying_and_follows_the_asset_redirect()
    {
        var (service, _, installer, http) = Make();
        Assert.True(await service.CheckAsync(userAsked: true));
        Assert.Equal(UpdateStage.Ready, service.View.Stage);
        Assert.Equal("2026.11.23", service.View.Version);
        Assert.NotNull(installer.Staged);
        Assert.Equal(Package, await File.ReadAllBytesAsync(installer.Staged!));
        Assert.Contains(AssetUrl, http.Calls);
        Assert.Contains("source=direct", http.Calls[0]);
        Assert.Null(http.Reported);
    }

    [Fact]
    public async Task With_automatic_install_off_it_only_offers_the_update()
    {
        var (service, core, installer, _) = Make();
        core.AutoInstall = false;
        await service.CheckAsync(userAsked: false);
        Assert.Equal(UpdateStage.Available, service.View.Stage);
        Assert.Null(installer.Staged);
        await service.UpdateNowAsync();
        Assert.Equal(UpdateStage.Ready, service.View.Stage);
    }

    [Fact]
    public async Task A_changed_package_installs_nothing_offers_no_link_and_is_reported()
    {
        var (service, core, installer, http) = Make();
        core.Sha = new string('0', 64);
        await service.CheckAsync(userAsked: false);
        Assert.Equal(UpdateStage.Hidden, service.View.Stage);
        Assert.Null(installer.Staged);
        Assert.Contains("\"reason\":\"hash\"", http.Reported);
        Assert.Empty(Directory.Exists(Path.Combine(_dir, "dl")) ? Directory.GetFiles(Path.Combine(_dir, "dl")) : Array.Empty<string>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_refused_manifest_is_reported_with_its_reason(bool autoInstall)
    {
        var (service, core, installer, http) = Make();
        core.AutoInstall = autoInstall;
        core.Refuse = "bad_signature";
        Assert.False(await service.CheckAsync(userAsked: false));
        Assert.Equal(UpdateFailure.Verification, service.Failure);
        Assert.Null(service.LastChecked);
        Assert.False(service.IsUpToDate);
        Assert.Equal(UpdateStage.Hidden, service.View.Stage);
        Assert.Null(installer.Staged);
        Assert.Contains("\"reason\":\"bad_signature\"", http.Reported);
        Assert.Contains("\"tag\":\"v2026.11.23\"", http.Reported);
    }

    [Fact]
    public async Task A_redirect_to_another_host_is_refused()
    {
        var (service, _, installer, http) = Make();
        http.Routes[PackageUrl] = () => Redirect("https://evil.example/package");
        await service.CheckAsync(userAsked: false);
        Assert.Null(installer.Staged);
        Assert.DoesNotContain("https://evil.example/package", http.Calls);
        Assert.Contains("\"reason\":\"host\"", http.Reported);
    }

    [Fact]
    public async Task A_bigger_file_than_the_manifest_says_is_refused()
    {
        var (service, core, installer, http) = Make();
        core.Size = 3;
        await service.CheckAsync(userAsked: false);
        Assert.Null(installer.Staged);
        Assert.Contains("\"reason\":\"hash\"", http.Reported);
    }

    [Fact]
    public async Task Offline_check_reports_false_and_shows_nothing()
    {
        var (service, _, _, http) = Make();
        http.Routes["config"] = () => throw new HttpRequestException("offline");
        Assert.False(await service.CheckAsync(userAsked: true));
        Assert.Equal(UpdateStage.Hidden, service.View.Stage);
    }

    [Fact]
    public async Task Download_only_builds_open_the_fixed_page_never_the_answers_and_the_bar_closes_per_version()
    {
        var (service, core, installer, _) = Make();
        installer.CanSelfUpdate = false;
        core.Prompt = core.Prompt with { Action = "download", ManifestUrl = null, Url = "https://example.com/elsewhere" };
        await service.CheckAsync(userAsked: false);
        Assert.Equal(UpdateStage.Available, service.View.Stage);
        Assert.True(service.View.DownloadOnly);
        Assert.Equal("https://github.com/Al-Ummah-Now/AlUmmahNowTools/releases", await service.UpdateNowAsync());
        service.Dismiss();
        Assert.Equal(new[] { "2026.11.23" }, core.Dismissed);
        Assert.Equal(UpdateStage.Hidden, service.View.Stage);
    }

    [Fact]
    public async Task Forced_and_required_soon_cannot_be_closed()
    {
        var (service, core, _, _) = Make();
        core.Prompt = core.Prompt with { Kind = "RequiredBar", Action = "none" };
        await service.CheckAsync(userAsked: false);
        Assert.Equal(UpdateStage.RequiredSoon, service.View.Stage);
        Assert.False(service.View.CanClose);
        service.Dismiss();
        Assert.Equal(UpdateStage.RequiredSoon, service.View.Stage);
        core.Prompt = core.Prompt with { Kind = "Forced", Action = "install", MessageEn = "Sign-in changed.", MessageAr = "تغيّر تسجيل الدخول." };
        await service.CheckAsync(userAsked: false);
        Assert.Equal(UpdateStage.Forced, service.View.Stage);
        Assert.Equal("تغيّر تسجيل الدخول.", service.View.MessageAr);
    }

    [Fact]
    public async Task Never_restarts_while_work_is_running()
    {
        var (busyService, _, busyInstaller, _) = Make(busy: true);
        await busyService.CheckAsync(userAsked: false);
        Assert.False(await busyService.RestartNowAsync());
        Assert.Equal(0, busyInstaller.Restarts);
        var (idle, _, idleInstaller, _) = Make();
        await idle.CheckAsync(userAsked: false);
        Assert.True(await idle.RestartNowAsync());
        Assert.Equal(1, idleInstaller.Restarts);
    }

    [Theory]
    [InlineData("install")]
    [InlineData("download")]
    [InlineData("notice")]
    public async Task Without_a_root_key_every_update_is_the_notice_with_the_fixed_page(string action)
    {
        var (service, core, installer, http) = Make(rootKey: false);
        core.Prompt = core.Prompt with { Action = action, Url = "https://example.com/elsewhere" };
        await service.CheckAsync(userAsked: true);
        Assert.Equal(UpdateStage.Available, service.View.Stage);
        Assert.True(service.View.DownloadOnly);
        Assert.False(service.CanSelfUpdate);
        Assert.Equal(UpdateService.DownloadPage, await service.UpdateNowAsync());
        core.Prompt = core.Prompt with { Kind = "Forced" };
        await service.CheckAsync(userAsked: true);
        Assert.Equal(UpdateStage.Forced, service.View.Stage);
        Assert.True(service.View.DownloadOnly);
        Assert.Equal(UpdateService.DownloadPage, await service.UpdateNowAsync());
        Assert.Null(installer.Staged);
        Assert.All(http.Calls, u => Assert.Contains("/api/v1/app-config?", u));
        Assert.All(http.Calls, u => Assert.Contains("source=managed", u));
    }

    [Fact]
    public async Task With_a_root_key_a_notice_answer_is_nothing_and_never_forces()
    {
        var (service, core, _, http) = Make();
        core.Prompt = core.Prompt with { Action = "notice" };
        await service.CheckAsync(userAsked: true);
        Assert.Equal(UpdateStage.Hidden, service.View.Stage);
        core.Prompt = core.Prompt with { Kind = "Forced" };
        await service.CheckAsync(userAsked: true);
        Assert.Equal(UpdateStage.RequiredSoon, service.View.Stage);
        Assert.Null(await service.UpdateNowAsync());
        Assert.Equal(2, http.Calls.Count);
    }

    /// <summary>The bar that can't be closed: no version, no notes, whatever the answer says (an unsigned notice, nothing available, a refused manifest).</summary>
    [Theory]
    [InlineData("RequiredBar", "none", null)]
    [InlineData("RequiredBar", "download", null)]
    [InlineData("Forced", "notice", null)]
    [InlineData("Forced", "install", "bad_signature")]
    public async Task Required_with_nothing_to_update_to_names_nothing(string kind, string action, string? refuse)
    {
        var (service, core, _, _) = Make();
        core.Refuse = refuse;
        core.Prompt = core.Prompt with { Kind = kind, Action = action, NotesEn = "new", NotesAr = "جديد", MessageEn = "m", MessageAr = "ر" };
        Assert.NotNull(core.Prompt.Version);
        await service.CheckAsync(userAsked: true);
        Assert.Equal(new UpdateView(UpdateStage.RequiredSoon), service.View);
    }

    [Fact]
    public async Task The_forced_screen_needs_a_verified_manifest_and_stays_through_the_update()
    {
        var (service, core, _, http) = Make();
        core.Prompt = core.Prompt with { Kind = "Forced" };
        core.Refuse = "bad_signature";
        await service.CheckAsync(userAsked: true);
        Assert.Equal(UpdateStage.RequiredSoon, service.View.Stage);
        Assert.Contains("\"reason\":\"bad_signature\"", http.Reported);
        core.Refuse = null;
        await service.CheckAsync(userAsked: true);
        Assert.Equal(UpdateStage.Forced, service.View.Stage);
        var stages = new List<UpdateView>();
        service.Changed += stages.Add;
        await service.UpdateNowAsync();
        Assert.All(stages, v => Assert.True(v.Required));
        Assert.Equal(UpdateStage.Ready, service.View.Stage);
        await service.CheckAsync(userAsked: true);
        Assert.True(service.View is { Stage: UpdateStage.Ready, Required: true });
    }

    [Fact]
    public async Task A_signed_manifest_for_another_version_than_the_answers_is_refused()
    {
        var (service, core, installer, http) = Make();
        core.Prompt = core.Prompt with { Version = "2026.11.24" };
        await service.CheckAsync(userAsked: true);
        Assert.Null(installer.Staged);
        Assert.Contains("\"reason\":\"wrong_tag\"", http.Reported);
    }

    [Fact]
    public async Task An_installer_that_fails_hides_the_bar_reports_no_refusal_and_is_tried_again()
    {
        var (service, _, installer, http) = Make();
        installer.Broken = new InvalidOperationException("disk");
        await service.CheckAsync(userAsked: false);
        Assert.Equal(UpdateStage.Hidden, service.View.Stage);
        Assert.Null(http.Reported);
        installer.Broken = null;
        await service.CheckAsync(userAsked: false);
        Assert.Equal(UpdateStage.Ready, service.View.Stage);
    }

    [Fact]
    public async Task A_file_swapped_after_staging_is_never_applied_on_exit_or_restart()
    {
        var (service, _, installer, http) = Make();
        await service.CheckAsync(userAsked: false);
        installer.Bad = "hash";
        Assert.False(await service.RestartNowAsync());
        Assert.Equal(0, installer.Restarts);
        Assert.Equal(UpdateStage.Hidden, service.View.Stage);
        Assert.Contains("\"reason\":\"hash\"", http.Reported);
        Assert.True(installer.Discarded > 0);

        var (again, _, onExit, _) = Make();
        await again.CheckAsync(userAsked: false);
        onExit.Bad = "hash";
        again.OnExit();
        Assert.Equal(0, onExit.Exits);
        Assert.True(onExit.Discarded > 0);
    }

    [Theory]
    [InlineData("yanked")]
    [InlineData("unknown_key")]
    public async Task A_yank_or_revocation_after_staging_cancels_the_staged_update(string refused)
    {
        // Between stage and quit, without another check: the keys known at exit decide
        var (service, core, installer, _) = Make();
        await service.CheckAsync(userAsked: false);
        core.Refuse = refused;
        service.OnExit();
        Assert.Equal(0, installer.Exits);

        // A check that still offers the version, with a key list that no longer trusts it
        var (checkedAgain, core2, installer2, http) = Make();
        await checkedAgain.CheckAsync(userAsked: false);
        core2.Refuse = refused;
        await checkedAgain.CheckAsync(userAsked: false);
        Assert.Equal(UpdateStage.Hidden, checkedAgain.View.Stage);
        Assert.Contains($"\"reason\":\"{refused}\"", http.Reported);
        core2.Refuse = null;
        checkedAgain.OnExit();
        Assert.Equal(0, installer2.Exits);
    }

    [Fact]
    public async Task A_check_that_no_longer_offers_the_staged_version_cancels_it()
    {
        var (service, core, installer, http) = Make();
        await service.CheckAsync(userAsked: false);
        core.Prompt = core.Prompt with { Kind = "None", Action = "none" };
        http.Routes["config"] = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"update\":{\"enabled\":true,\"action\":\"none\",\"tag\":null}}") };
        await service.CheckAsync(userAsked: false);
        Assert.Equal(UpdateStage.Hidden, service.View.Stage);
        Assert.Equal(1, installer.Discarded);
        service.OnExit();
        Assert.Equal(0, installer.Exits);
        Assert.Null(http.Reported);
    }

    [Fact]
    public async Task Closing_the_ready_bar_hides_it_and_the_update_still_installs_on_exit()
    {
        var (service, core, installer, _) = Make();
        await service.CheckAsync(userAsked: false);
        service.Dismiss();
        core.Prompt = core.Prompt with { Kind = "None", Version = null };
        await service.CheckAsync(userAsked: false);
        Assert.Equal(UpdateStage.Hidden, service.View.Stage);
        service.OnExit();
        Assert.Equal(1, installer.Exits);
    }

    [Fact]
    public async Task Restart_now_starts_the_updater_once()
    {
        var (service, _, installer, _) = Make();
        await service.CheckAsync(userAsked: false);
        Assert.True(await service.RestartNowAsync());
        service.OnExit();
        Assert.False(await service.RestartNowAsync());
        Assert.Equal(1, installer.Restarts);
        Assert.Equal(0, installer.Exits);
    }

    [Theory]
    [InlineData("{\"update\":{\"enabled\":true},\"config\":{\"updates.autoInstallDefault\":false}}", null, false)]
    [InlineData("{\"update\":{\"enabled\":true},\"config\":{\"updates.autoInstallDefault\":true}}", null, true)]
    [InlineData("{\"update\":{\"enabled\":true},\"config\":{}}", null, true)]
    [InlineData("{\"update\":{\"enabled\":true}}", null, true)]
    [InlineData("{\"update\":{\"enabled\":true},\"config\":{\"updates.autoInstallDefault\":false}}", true, true)]
    [InlineData("{\"update\":{\"enabled\":true},\"config\":{\"updates.autoInstallDefault\":true}}", false, false)]
    public async Task The_admin_default_applies_until_the_user_chooses(string answer, bool? choice, bool installs)
    {
        var (service, core, installer, http) = Make();
        http.Routes["config"] = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer) };
        core.AutoInstall = choice;
        await service.CheckAsync(userAsked: false);
        Assert.Equal(installs, service.AutoInstall);
        Assert.Equal(installs ? UpdateStage.Ready : UpdateStage.Available, service.View.Stage);
        Assert.Equal(installs, installer.Staged is not null);
    }

    [Fact]
    public async Task An_upper_case_hash_in_the_manifest_is_the_same_hash()
    {
        var (service, core, _, _) = Make();
        core.Sha = core.Sha.ToUpperInvariant();
        await service.CheckAsync(userAsked: false);
        Assert.Equal(UpdateStage.Ready, service.View.Stage);
    }

    [Fact]
    public async Task A_staged_update_installs_as_the_app_exits_and_not_before()
    {
        var (service, _, installer, _) = Make();
        service.OnExit();
        Assert.Equal(0, installer.Exits);
        await service.CheckAsync(userAsked: false);
        Assert.Equal(0, installer.Exits);
        service.OnExit();
        Assert.Equal(1, installer.Exits);
    }

    [Theory]
    [InlineData("restart")]
    [InlineData("exit")]
    public async Task The_update_state_is_saved_after_every_check_of_a_manifest(string how)
    {
        var (service, _, installer, _) = Make();
        var path = Path.Combine(_dir, "updates.json");
        var saved = new List<string>();
        installer.OnHandOver = () => saved.Add(File.ReadAllText(path));
        await service.CheckAsync(userAsked: false);
        // A save lost meanwhile (another copy's, a full disk) is made good before the hand-over
        File.Delete(path);
        if (how == "restart") Assert.True(await service.RestartNowAsync());
        else service.OnExit();
        // Restart now is checked before the app quits, and again at the hand-over
        Assert.Equal(new[] { "{\"verified\":1}", how == "restart" ? "{\"verified\":3}" : "{\"verified\":2}" }, saved);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task What_a_check_learns_is_there_after_a_restart_even_if_the_update_was_never_staged(bool downloads)
    {
        var v = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "app-updates-signed-vector.json"))).RootElement;
        string Text(string name) => v.GetProperty(name).GetString()!;
        AlUmmahNow.Core.UpdateChecker Checker(string? state) => new("AlUmmahNowTools", new[] { Text("rootPublicKey") }, "2026.11.22", false, state, Text("keyList"), Text("keyListSig"));
        var http = new FakeHttp();
        http.Routes["config"] = () => Ok(Encoding.UTF8.GetBytes($"{{\"update\":{{\"enabled\":true,\"status\":\"recommended\",\"minimumVersion\":\"0.0.0\",\"latestVersion\":\"2026.11.23\",\"channel\":\"stable\",\"action\":\"install\",\"manifestUrl\":\"{ManifestUrl}\",\"tag\":\"{Tag}\",\"signed\":true,\"available\":true,\"checkHours\":6}}}}"));
        http.Routes[ManifestUrl] = () => Ok(Encoding.UTF8.GetBytes(Text("manifest")));
        http.Routes[ManifestUrl + ".sig"] = () => Ok(Encoding.UTF8.GetBytes(Text("manifestSig")));
        var path = Path.Combine(_dir, "updates.json");
        string? during = null;
        var package = System.Text.Json.JsonDocument.Parse(Text("manifest")).RootElement.GetProperty("artifacts")[0].GetProperty("url").GetString()!;
        // The app ends here: what is on the disk by now is all the next start has
        http.Routes[package] = () =>
        {
            during = File.ReadAllText(path);
            return downloads ? Ok(new byte[34]) : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        };
        using (var core = new CoreUpdateChecker(Checker(null)))
        {
            using var service = new UpdateService(http, () => new Uri("https://videos.api.example.com"), core, new FakeInstaller(), path, Path.Combine(_dir, "dl"), "2026.11.22", "windows", "x64", () => false, true);
            await service.CheckAsync(userAsked: true);
            Assert.NotEqual(UpdateStage.Ready, service.View.Stage);
        }
        Assert.NotNull(during);
        foreach (var saved in new[] { during, File.ReadAllText(path) })
        {
            using var restarted = Checker(saved);
            var state = System.Text.Json.JsonDocument.Parse(restarted.StateJson()).RootElement;
            Assert.Equal("2026.11.23", state.GetProperty("floor").GetString());
            Assert.Contains("2026.11.21", state.GetProperty("yanked").EnumerateArray().Select(y => y.GetString()));
        }
    }

    [Fact]
    public void A_handler_that_follows_redirects_by_itself_is_refused()
    {
        Assert.Throws<ArgumentException>(() => new UpdateService(new SocketsHttpHandler(), () => new Uri("https://x"), new FakeCore(), new FakeInstaller(), Path.Combine(_dir, "s.json"), _dir, "1.0.0", "windows", "x64", () => false, true));
    }

    [Theory]
    [InlineData("velopack-full", "windows", ".nupkg")]
    [InlineData("msi", "windows", ".msi")]
    [InlineData("zip", "windows", ".zip")]
    [InlineData("tar", "linux", ".tar.gz")]
    public async Task Picks_artifact_matching_installer_kind_verifies_hash_and_re_verifies_on_exit(string kind, string platform, string expectedExt)
    {
        var payload = Encoding.UTF8.GetBytes($"payload-for-{kind}");
        var sha = Convert.ToHexStringLower(SHA256.HashData(payload));
        var url = $"https://github.com/Al-Ummah-Now/AlUmmahNowTools/releases/download/v2026.11.23/pkg{expectedExt}";
        var otherUrl = "https://github.com/Al-Ummah-Now/AlUmmahNowTools/releases/download/v2026.11.23/other.bin";

        var core = new FakeCore
        {
            CustomArtifacts = new[]
            {
                new CoreArtifact("tools", platform, "x64", kind == "zip" ? "msi" : "zip", otherUrl, new string('0', 64), 10),
                new CoreArtifact("tools", platform, "x64", kind, url, sha, (ulong)payload.Length),
            },
        };
        var installer = new FakeInstaller { ArtifactKind = kind };
        var http = new FakeHttp();
        http.Routes[ManifestUrl] = () => Ok(Encoding.UTF8.GetBytes("{}"));
        http.Routes[ManifestUrl + ".sig"] = () => Ok(Encoding.UTF8.GetBytes("{\"signatures\":[]}"));
        http.Routes[url] = () => Redirect(AssetUrl);
        http.Routes[AssetUrl] = () => Ok(payload);

        using var service = new UpdateService(http, () => new Uri("https://videos.api.alummahnow.net"), core, installer,
            Path.Combine(_dir, $"updates-{kind}.json"), Path.Combine(_dir, $"dl-{kind}"), "2026.11.22", platform, "x64", () => false, hasRootKey: true);

        Assert.True(await service.CheckNowAsync());
        Assert.Equal(UpdateStage.Ready, service.View.Stage);
        Assert.NotNull(installer.Staged);
        Assert.EndsWith(expectedExt, installer.Staged, StringComparison.Ordinal);
        Assert.Equal(kind, installer.StagedArtifact?.Kind);
        Assert.DoesNotContain(otherUrl, http.Calls);

        // Tampered on disk before exit -> VerifyStaged refuses and does not apply
        installer.Bad = "hash";
        Assert.False(service.OnExit());
        Assert.Equal(0, installer.Exits);
        Assert.Equal(1, installer.Discarded);

        // Fresh check & clean exit -> applies
        installer.Bad = null;
        Assert.True(await service.CheckAsync(userAsked: false));
        Assert.True(service.OnExit());
        Assert.Equal(1, installer.Exits);
    }

    [Fact]
    public async Task Refuses_manifest_with_bad_manifest_when_installer_artifact_kind_is_missing()
    {
        var (service, core, installer, http) = Make();
        installer.ArtifactKind = "msi";
        // FakeCore only serves velopack-full by default
        Assert.False(await service.CheckNowAsync());
        Assert.Equal(UpdateFailure.Verification, service.Failure);
        Assert.Null(installer.Staged);
        Assert.NotNull(http.Reported);
        Assert.Contains("\"reason\":\"bad_manifest\"", http.Reported);
    }

    [Theory]
    [InlineData("velopack-full")]
    [InlineData("msi")]
    [InlineData("zip")]
    [InlineData("tar")]
    public async Task Sends_kind_query_parameter_when_self_update_is_enabled_and_omits_it_when_disabled(string kind)
    {
        var (directService, directCore, directInstaller, directHttp) = Make();
        directInstaller.ArtifactKind = kind;
        directCore.Prompt = directCore.Prompt with { Kind = "None", Action = "none" };
        directHttp.Routes["config"] = () => Json(CurrentAnswer);
        await directService.CheckNowAsync();
        Assert.Single(directHttp.Calls);
        Assert.Contains("source=direct", directHttp.Calls[0]);
        Assert.Contains($"&kind={kind}", directHttp.Calls[0]);

        var (managedService, managedCore, managedInstaller, managedHttp) = Make();
        managedInstaller.ArtifactKind = kind;
        managedInstaller.CanSelfUpdate = false;
        managedCore.Prompt = managedCore.Prompt with { Kind = "None", Action = "none" };
        managedHttp.Routes["config"] = () => Json(CurrentAnswer);
        await managedService.CheckNowAsync();
        Assert.Single(managedHttp.Calls);
        Assert.Contains("source=managed", managedHttp.Calls[0]);
        Assert.DoesNotContain("&kind=", managedHttp.Calls[0]);
    }
}
