using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AlUmmahNow.ToolsCore;
using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.VisualImporterUno.Shell;
using AlUmmahNow.VisualImporterUno.ViewModels;
using FluentAssertions;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

/// <summary>The owner of a new channel: the admin until somebody else is chosen, and still that person after anything that fails.</summary>
[Collection("CultureSensitive")]
public sealed class ChannelOwnerPickerTests : IDisposable
{
    private static readonly ChannelOwner Self = new("usr_self", "Mariam", Email: "mariam@example.org");
    private static readonly ChannelOwner Ahmad = new("usr_ahmad", "Ahmad", Email: "ahmad@example.org");
    private static readonly ChannelOwner Invited = new("usr_invited", "Idris", Email: "idris@example.org", Invite: new("invited"));
    private static readonly ChannelOwner Banned = new("usr_banned", "Nur", IsBanned: true);

    private readonly CultureInfo _culture = CultureInfo.CurrentUICulture;
    private readonly Dictionary<string, TaskCompletionSource<IReadOnlyList<ChannelOwner>>> _answers = new();
    private readonly List<string> _asked = new();
    private readonly ChannelOwnerPicker _picker;

    public ChannelOwnerPickerTests()
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");
        _picker = new ChannelOwnerPicker(true, Self, (query, _) =>
        {
            _asked.Add(query);
            return Answer(query).Task;
        }, TimeSpan.Zero);
    }

    public void Dispose()
    {
        _picker.Dispose();
        CultureInfo.CurrentUICulture = _culture;
    }

    private TaskCompletionSource<IReadOnlyList<ChannelOwner>> Answer(string query) =>
        _answers.TryGetValue(query, out var answer) ? answer : _answers[query] = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private Task Search(string query, params ChannelOwner[] found)
    {
        Answer(query).SetResult(found);
        return _picker.Search.SearchAsync(query);
    }

    [Fact]
    public void TheAdmin_IsTheOwner_UntilSomebodyElseIsChosen()
    {
        _picker.Chosen.Should().BeNull();
        (_picker.Name, _picker.Contact, _picker.IsOther).Should().Be((Loc.Get("Import_OwnerYou"), "mariam@example.org", false));
        _picker.Choose(Ahmad);
        (_picker.Name, _picker.Contact, _picker.IsOther).Should().Be(("Ahmad", "ahmad@example.org", true));
        _picker.Spoken.Should().Contain("Ahmad").And.Contain("ahmad@example.org");
        _picker.ChooseSelf();
        _picker.Chosen.Should().BeNull();
        _picker.Choose(Self);
        _picker.Chosen.Should().BeNull("choosing oneself is the default");
    }

    [Fact]
    public async Task TheEmptyBox_OffersTheAdmin_WithoutAskingTheServer()
    {
        await _picker.Search.SearchAsync("");
        _picker.Search.Rows.Should().ContainSingle().Which.Mark.Should().Be(Loc.Get("Import_OwnerYou"));
        _asked.Should().BeEmpty();
    }

    [Fact]
    public async Task Rows_TellPeopleApart_MarkTheInvited_AndNeverOfferTheBanned()
    {
        await Search("ah", Ahmad, Invited, Banned);
        _picker.Search.Rows.Select(r => (r.Title, r.Detail, r.Mark, CanChoose: r.Choice is not null)).Should().Equal(
            ("Ahmad", "ahmad@example.org", null, true),
            ("Idris", "idris@example.org", Loc.Get("Import_OwnerInvited"), true),
            ("Nur", Loc.Get("Import_OwnerNoEmail"), Loc.Get("Import_OwnerBanned"), false));
        _picker.Search.Rows[1].ToString().Should().Contain("idris@example.org").And.Contain(Loc.Get("Import_OwnerInvited"));
    }

    [Fact]
    public async Task NothingFound_AndTooShort_AreSaidApart()
    {
        await Search("zz");
        _picker.Search.Rows.Single().Title.Should().Be(Loc.Get("Import_OwnerNone"));
        await Search("z");
        _picker.Search.Rows.Single().Title.Should().Be(Loc.Get("Import_OwnerTypeMore"));
    }

    [Fact]
    public async Task AnOlderAnswer_NeverReplacesANewerOne()
    {
        var older = _picker.Search.SearchAsync("ah");
        await Task.Delay(50);
        await Search("id", Invited);
        Answer("ah").SetResult([Ahmad]);
        await older;
        _picker.Search.Rows.Select(r => r.Title).Should().Equal("Idris");
    }

    [Fact]
    public async Task AFailedSearch_SaysWhyAtTheField_AndKeepsTheChoice()
    {
        _picker.Choose(Ahmad);
        foreach (var (query, error, said) in new (string, ImportApiException, string)[]
        {
            ("aa", new(403, "forbidden", "no"), "Import_OwnerSearchForbidden"),
            ("bb", new(0, "unreachable", "no"), "Import_OwnerOffline"),
        })
        {
            Answer(query).SetException(error);
            await _picker.Search.SearchAsync(query);
            _picker.Error.Should().Be(Loc.Get(said));
            _picker.Chosen.Should().Be(Ahmad);
        }
        await Search("ah", Ahmad);
        _picker.Error.Should().BeEmpty();
    }

    // ---------------------------------------------------------------- Making the channel

    private sealed class Server : HttpMessageHandler
    {
        public readonly List<JsonObject> Sent = new();
        public (HttpStatusCode Status, string Body) Answer = (HttpStatusCode.Created, "{\"success\":true,\"result\":{\"channel\":{\"id\":\"ch_1\",\"name\":\"Fiqh\"}}}");

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath == "/api/admin/import/channels") Sent.Add(JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!.AsObject());
            return new(Answer.Status) { Content = new StringContent(Answer.Body, Encoding.UTF8, "application/json") };
        }

        public void Refuse(HttpStatusCode status, string code) => Answer = (status, $"{{\"success\":false,\"code\":\"{code}\",\"error\":\"x\"}}");
    }

    private static async Task With(Func<BulkImportViewModel, Server, Task> test, string? role = "super_admin")
    {
        var before = Environment.GetEnvironmentVariable("TOOLS_DEMO_ROLE");
        Environment.SetEnvironmentVariable("TOOLS_DEMO_ROLE", role);
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var shell = ShellState.Start("", new ShellDemo(new ToolsPreferences { PrimaryLanguage = "en" }, "staff"));
            using var session = shell.Session;
            await session.RestoreAsync();
            var server = new Server();
            using var workspace = new ImportWorkspace(shell, new ImportQueue(Path.Combine(folder.FullName, "queue.json"), []), server);
            using var view = new BulkImportViewModel(shell, workspace, dispatcher: null);
            await test(view, server);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TOOLS_DEMO_ROLE", before);
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public Task TheField_IsHidden_FromAnAccountThatMayNotSearch() => With(async (view, server) =>
    {
        using var picker = view.NewOwnerPicker();
        picker.Shown.Should().BeFalse();
        (await view.CreateChannelAsync("Fiqh", "الفقه", null, null, null, picker)).Succeeded.Should().BeTrue();
        server.Sent.Single().ContainsKey("ownerId").Should().BeFalse();
    }, role: null);

    [Fact]
    public Task TheChosenOwner_GetsTheChannel_AndThePageSaysSo() => With(async (view, server) =>
    {
        using var picker = view.NewOwnerPicker();
        picker.Shown.Should().BeTrue();
        picker.Choose(Invited);
        (await view.CreateChannelAsync("Fiqh", "الفقه", null, null, null, picker)).Succeeded.Should().BeTrue();
        server.Sent.Single()["ownerId"]!.GetValue<string>().Should().Be("usr_invited");
        view.SelectedChannel!.OwnerEmail.Should().Be("idris@example.org");
        view.ChannelMade.Should().Contain("Idris").And.Contain(Loc.Get("Import_ChannelMadeInvited"));
        view.SelectedChannel = null;
        view.ChannelMade.Should().BeEmpty("it was about the channel before");
    });

    [Fact]
    public Task TheAdminsOwnChannel_NamesNoOwnerToTheServer() => With(async (view, server) =>
    {
        using var picker = view.NewOwnerPicker();
        (await view.CreateChannelAsync("Fiqh", "الفقه", null, null, null, picker)).Succeeded.Should().BeTrue();
        server.Sent.Single().ContainsKey("ownerId").Should().BeFalse();
        view.ChannelMade.Should().Be(Loc.Get("Import_ChannelMadeSelf"));
    });

    [Fact]
    public Task ARefusedOwner_IsSaidAtTheField_AndStaysChosen() => With(async (view, server) =>
    {
        using var picker = view.NewOwnerPicker();
        picker.Choose(Ahmad);
        foreach (var (status, code, said) in new[] { (HttpStatusCode.NotFound, "user_not_found", "Import_OwnerGone"), (HttpStatusCode.Forbidden, "forbidden", "Import_OwnerForbidden") })
        {
            server.Refuse(status, code);
            var outcome = await view.CreateChannelAsync("Fiqh", "الفقه", null, null, null, picker);
            (outcome.Succeeded, outcome.OwnerRefused, outcome.Error).Should().Be((false, true, null));
            picker.Error.Should().Be(Loc.Get(said));
            picker.Chosen.Should().Be(Ahmad);
        }
    });

    [Fact]
    public Task AnyOtherFailure_KeepsTheChoiceToo_AndANameInUseIsNotCalledATakenHandle() => With(async (view, server) =>
    {
        using var picker = view.NewOwnerPicker();
        picker.Choose(Ahmad);
        foreach (var (status, code, said) in new[] { (HttpStatusCode.Conflict, "handle_taken", "Import_NewChannelTaken"), (HttpStatusCode.Conflict, "duplicate_channel_name", "Import_NewChannelNameUsedOther") })
        {
            server.Refuse(status, code);
            (await view.CreateChannelAsync("Fiqh", "الفقه", null, null, null, picker)).Error.Should().Be(Loc.Get(said));
            picker.Chosen.Should().Be(Ahmad);
        }
    });

    [Fact]
    public Task ANameTypedButNotChosen_MakesNoChannel() => With(async (view, server) =>
    {
        using var picker = view.NewOwnerPicker();
        picker.Typed = "ahm";
        (await view.CreateChannelAsync("Fiqh", "الفقه", null, null, null, picker)).OwnerRefused.Should().BeTrue();
        picker.Error.Should().Be(Loc.Get("Import_OwnerNotChosen"));
        server.Sent.Should().BeEmpty();
        picker.Choose(Ahmad);
        (await view.CreateChannelAsync("Fiqh", "الفقه", null, null, null, picker)).Succeeded.Should().BeTrue();
    });

    [Theory]
    [InlineData("en")]
    [InlineData("ar")]
    public void EveryText_IsThere(string language)
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
        foreach (var key in new[] { "OwnerWill", "OwnerYou", "OwnerSearchName", "OwnerInvited", "OwnerBanned", "OwnerNoEmail", "OwnerNoName", "OwnerTypeMore", "OwnerNone", "OwnerNotChosen", "OwnerGone", "OwnerForbidden",
            "OwnerSearchForbidden", "OwnerOffline", "OwnerSearchFailed", "NewChannelBodyOwner", "NewChannelNameUsedSelf", "NewChannelNameUsedOther", "ChannelMadeSelf", "ChannelMadeOther", "ChannelMadeInvited" })
            Loc.Get("Import_" + key).Should().NotBe("Import_" + key);
    }
}
