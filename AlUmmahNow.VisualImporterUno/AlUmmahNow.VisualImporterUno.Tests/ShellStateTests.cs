using System.Net;
using System.Text;
using AlUmmahNow.ToolsCore;
using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.VisualImporterUno.Shell;
using FluentAssertions;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

public sealed class ShellStateTests
{
    private static string TempPreferencesPath() =>
        Path.Combine(Path.GetTempPath(), $"aun-tools-prefs-{Guid.NewGuid():N}", "preferences.json");

    [Theory]
    [InlineData("signed-out", SessionState.SignedOut)]
    [InlineData("not-staff", SessionState.NotStaff)]
    [InlineData("unreachable", SessionState.Unreachable)]
    [InlineData("staff", SessionState.Staff)]
    public async Task ShellDemo_DrivesSessionToExpectedState(string demoState, SessionState expected)
    {
        var prefs = new ToolsPreferences { Language = "en", Theme = ToolsTheme.Dark, Environment = ToolsEnvironmentKind.Production };
        var demo = new ShellDemo(prefs, demoState);
        var state = new ShellState(TempPreferencesPath(), demo);

        try
        {
            await demo.DriveAsync(state.Session);
            state.Session.State.Should().Be(expected);
        }
        finally
        {
            state.Session.Dispose();
        }
    }

    [Fact]
    public async Task ShellState_UpdatesThemeSpeechModelAndEnvironment_AndRaisesEvents()
    {
        var prefs = new ToolsPreferences { Language = "en", Theme = ToolsTheme.Dark, Environment = ToolsEnvironmentKind.Production };
        var demo = new ShellDemo(prefs, "staff");
        var state = new ShellState(TempPreferencesPath(), demo);

        try
        {
            var themeChanged = 0;
            var sessionChanged = 0;
            state.ThemeChanged += (_, _) => themeChanged++;
            state.Changed += (_, _) => sessionChanged++;

            state.SetTheme(ToolsTheme.Light);
            state.Preferences.Theme.Should().Be(ToolsTheme.Light);
            themeChanged.Should().Be(1);

            state.SetSpeechModel("large-v3-turbo");
            state.Preferences.SpeechModel.Should().Be("large-v3-turbo");

            await state.SwitchEnvironmentAsync(ToolsEnvironmentKind.Qa);
            state.Preferences.Environment.Should().Be(ToolsEnvironmentKind.Qa);
            state.Session.Environment.Kind.Should().Be(ToolsEnvironmentKind.Qa);
            state.Session.State.Should().Be(SessionState.Staff);
            sessionChanged.Should().BeGreaterThan(0);
        }
        finally
        {
            state.Session.Dispose();
        }
    }

    [Fact]
    public async Task ImportWorkspace_CreateApiClient_WiresPost401ForceRefreshAndSessionGate()
    {
        var backend = new RefreshableTestAuth();
        using var session = new ToolsSession(
            ToolsEnvironment.Qa,
            backend,
            new AdminApiClient(ToolsEnvironment.Qa.AdminApi, new SimpleHandler(_ => new HttpResponseMessage(HttpStatusCode.OK))),
            new NoopBrowser(),
            ("Signed in", "تم"));

        var active = true;
        var handler = new SimpleHandler(req =>
        {
            var token = req.Headers.Authorization?.Parameter;
            if (token == "tok-cached-1")
                return new HttpResponseMessage(HttpStatusCode.Unauthorized)
                {
                    Content = new StringContent("{\"success\":false,\"code\":\"unauthorized\",\"error\":\"Expired\"}", Encoding.UTF8, "application/json"),
                };
            if (token == "tok-refreshed-2")
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"success\":true,\"result\":{\"results\":[{\"language\":\"en\",\"jobId\":\"job-1\",\"status\":\"queued\"}]}}", Encoding.UTF8, "application/json"),
                };
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        });

        var api = ImportWorkspace.CreateApiClient(ToolsEnvironment.Qa, session, () => active, handler);
        var results = await api.RequestTranslationsAsync("item-1", "ar", ["en"]);

        results.Should().ContainSingle().Which.JobId.Should().Be("job-1");
        backend.AccessCalls.Should().Be(1);
        backend.RefreshCalls.Should().Be(1);

        active = false;
        var act = () => api.RequestTranslationsAsync("item-2", "ar", ["en"]);
        var ex = await act.Should().ThrowAsync<ImportApiException>();
        ex.Which.Status.Should().Be(401);
        ex.Which.Code.Should().Be("signed_out");
    }

    private sealed class RefreshableTestAuth : IAuthBackend
    {
        private string _token = "tok-cached-1";
        public int AccessCalls { get; private set; }
        public int RefreshCalls { get; private set; }

        public string BeginLogin(string redirectUri) => "https://auth.example/authorize";
        public Task<ToolsAccount> CompleteLoginAsync(string redirect) => Task.FromResult(new ToolsAccount("usr_1", "staff@example.org", "Staff"));
        public ToolsAccount? Active() => new("usr_1", "staff@example.org", "Staff");

        public Task<string?> AccessTokenAsync()
        {
            AccessCalls++;
            return Task.FromResult<string?>(_token);
        }

        public Task<string?> RefreshAccessTokenAsync()
        {
            RefreshCalls++;
            _token = "tok-refreshed-2";
            return Task.FromResult<string?>(_token);
        }

        public Task SignOutAsync(string userId) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class NoopBrowser : IBrowserLauncher
    {
        public void Open(Uri url) { }
    }

    private sealed class SimpleHandler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(answer(request));
    }
}
