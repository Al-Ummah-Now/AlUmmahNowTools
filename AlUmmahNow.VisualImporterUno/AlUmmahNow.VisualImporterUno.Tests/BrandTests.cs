using System.Text.Json;
using AlUmmahNow.ToolsCore;
using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.ToolsCore.Tenancy;
using AlUmmahNow.VisualImporterUno.Services;
using AlUmmahNow.VisualImporterUno.Shell;
using AlUmmahNow.VisualImporterUno.ViewModels;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

/// <summary>The open brand decides the sign-in, the queue and the settings; with one brand the app looks as it always did.</summary>
[Collection("CultureSensitive")]
public sealed class BrandTests : IDisposable
{
    private readonly string _path = Path.Combine(Directory.CreateTempSubdirectory("aun-tools-brands-").FullName, "preferences.json");
    private readonly List<(string Brand, ToolsEnvironmentKind Kind, SignIn Auth)> _opened = new();

    public void Dispose()
    {
        ConfirmDialog.Answer = null;
        Directory.Delete(Path.GetDirectoryName(_path)!, recursive: true);
    }

    private static readonly IReadOnlyList<ToolsBrand> Two =
    [
        ToolsBrands.Default,
        new("testbrand", "Test Brand", "علامة اختبار",
        [
            new ToolsEnvironment("testbrand", ToolsEnvironmentKind.Production, new Uri("https://auth.testbrand.test"), "c1", new Uri("https://admin-api.testbrand.test"), new Uri("https://api.testbrand.test")),
            new ToolsEnvironment("testbrand", ToolsEnvironmentKind.Qa, new Uri("https://auth.qa.testbrand.test"), "c2", new Uri("https://admin-api.qa.testbrand.test"), new Uri("https://api.qa.testbrand.test")),
        ]),
    ];

    /// <summary>Signed out, so nothing is asked of a server.</summary>
    private sealed class SignIn : IAuthBackend
    {
        public bool Disposed { get; private set; }
        public string BeginLogin(string redirectUri) => throw new NotSupportedException();
        public Task<ToolsAccount> CompleteLoginAsync(string redirect) => throw new NotSupportedException();
        public ToolsAccount? Active() => null;
        public Task<string?> AccessTokenAsync() => Task.FromResult<string?>(null);
        public Task SignOutAsync(string userId) => Task.CompletedTask;
        public void Dispose() => Disposed = true;
    }

    private ShellState Open(IReadOnlyList<ToolsBrand>? brands = null) => new(_path, null, brands ?? Two, environment =>
    {
        var auth = new SignIn();
        _opened.Add((environment.BrandId, environment.Kind, auth));
        return auth;
    });

    [Fact]
    public async Task Each_brand_has_its_own_session_and_settings_and_the_app_remembers_the_open_one()
    {
        // An install from before there were brands
        await File.WriteAllTextAsync(_path, """{"Language":"ar","Theme":"Light","Environment":"Stage","SpeechModel":"small","EncodeHere":false}""");
        var state = Open();
        state.Brand.Id.Should().Be("default");
        state.Session.Environment.Should().Be(ToolsEnvironment.Stage);
        state.BrandPreferences.Should().BeSameAs(state.Preferences);

        await state.SwitchBrandAsync("testbrand");
        state.Session.Environment.AdminApi.Host.Should().Be("admin-api.testbrand.test");
        _opened[0].Auth.Disposed.Should().BeTrue();
        (state.BrandPreferences.SpeechModel, state.BrandPreferences.EncodeHere).Should().Be(((string?)null, true), "Al Ummah Now's choices are not another brand's");
        state.Preferences.Language.Should().Be("ar");
        state.ShownBrand.Should().Be("علامة اختبار");
        state.SetSpeechModel("large-v3-turbo");
        state.SetSendDiagnosticLogs(true);
        await state.SwitchEnvironmentAsync(ToolsEnvironmentKind.Stage);
        state.Session.Environment.Kind.Should().Be(ToolsEnvironmentKind.Production, "the brand has no stage");
        await state.SwitchEnvironmentAsync(ToolsEnvironmentKind.Qa);
        state.Session.Environment.VideosApi.Host.Should().Be("api.qa.testbrand.test");

        // The next start
        var again = Open();
        (again.Brand.Id, again.Session.Environment.Kind, again.BrandPreferences.SpeechModel, again.BrandPreferences.SendDiagnosticLogs)
            .Should().Be(("testbrand", ToolsEnvironmentKind.Qa, "large-v3-turbo", true));
        await again.SwitchBrandAsync("default");
        again.Session.Environment.Should().Be(ToolsEnvironment.Stage);
        (again.BrandPreferences.SpeechModel, again.BrandPreferences.EncodeHere, again.BrandPreferences.SendDiagnosticLogs).Should().Be(("small", false, false));
        JsonDocument.Parse(await File.ReadAllTextAsync(_path)).RootElement.TryGetProperty("Brand", out _).Should().BeFalse();
    }

    [Fact]
    public void A_remembered_brand_that_is_not_offered_opens_Al_Ummah_Now_with_its_own_sign_in()
    {
        File.WriteAllText(_path, """{"Brand":"testbrand","Environment":"Qa"}""");
        var state = Open(ToolsBrands.Offered);
        state.Session.Environment.Should().Be(ToolsEnvironment.Qa);
        _opened.Should().ContainSingle().Which.Brand.Should().Be("default");
    }

    [Fact]
    public async Task The_folder_scanner_stops_for_the_old_brand_and_starts_for_the_new_one()
    {
        var state = Open();
        state.ScannerDataDirectory.Should().BeNull();
        var calls = new List<string>();
        state.Scanner = (() => { calls.Add("stop " + state.Brand.Id); return Task.FromResult(true); }, () => { calls.Add("start " + state.Brand.Id); return Task.CompletedTask; });
        await state.SwitchBrandAsync("testbrand");
        calls.Should().Equal("stop default", "start testbrand");
        state.ScannerDataDirectory.Should().Be(Path.Combine(Path.GetDirectoryName(_path)!, "aun-tenants", "testbrand"));
    }

    [Fact]
    public async Task A_scanner_of_another_brand_is_not_used()
    {
        await using var host = ScannerTestHost.Build(new ScannerTestState());
        await host.StartAsync();
        string? folder = null;
        await using var manager = new FileScanServiceManager(NullLogger<FileScanServiceManager>.Instance, host.Urls.Single()) { DataDirectory = () => folder };
        (await manager.EnsureServiceRunningAsync()).Should().BeTrue();
        folder = "/another/brands";
        (await manager.EnsureServiceRunningAsync()).Should().BeFalse();
    }

    [Fact]
    public void With_one_brand_no_text_names_it()
    {
        var state = Open(ToolsBrands.Offered);
        state.ShowsBrand.Should().BeFalse();
        state.ShownBrand.Should().BeNull();
        BrandText.With("Add 2 videos to the queue", state.ShownBrand).Should().Be("Add 2 videos to the queue");
        var question = new ConfirmRequest("Remove?", ["Gone"], "Remove");
        BrandText.With(question, state.ShownBrand).Should().BeSameAs(question);
    }

    [Fact]
    public void With_a_choice_of_brand_the_import_button_and_every_question_name_the_open_one()
    {
        var demo = new ShellDemo(new ToolsPreferences { Brand = "testbrand" }, "staff");
        var shell = new ShellState(_path, demo, Two);
        using var queue = new ImportQueue(Path.Combine(Path.GetDirectoryName(_path)!, "queue.json"), []);
        using var workspace = new ImportWorkspace(shell, queue);
        workspace.Environment.BrandId.Should().Be("testbrand");
        using var page = new BulkImportViewModel(shell, workspace, null);
        page.SelectAllCommand.Execute(null);
        page.AddButtonText.Should().EndWith("Test Brand");
        BrandText.With(new ConfirmRequest("Remove?", ["Gone"], "Remove"), shell.ShownBrand).Lines.Should().Equal("Brand: Test Brand", "Gone");
    }
}
