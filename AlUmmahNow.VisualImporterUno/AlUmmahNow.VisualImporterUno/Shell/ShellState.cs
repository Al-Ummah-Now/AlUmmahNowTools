using System.Globalization;
using System.Net;
using System.Text;
using AlUmmahNow.ToolsCore;
using AlUmmahNow.ToolsCore.Tenancy;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.Resources;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>
/// The app's shell state (wiki TOOLS-ADMIN TA-10): preferences, the open brand, and the sign-in session of its chosen
/// environment. One per process; the shell UI listens to <see cref="Changed"/>.
/// </summary>
public sealed class ShellState
{
    private readonly string _preferencesPath;
    private readonly Func<ToolsEnvironment, IAuthBackend> _auth;

    public ShellState(string preferencesPath, ShellDemo? demo) : this(preferencesPath, demo, ToolsBrands.Offered)
    {
    }

    /// <param name="auth">Tests: the sign-in, in place of the computer's token store</param>
    internal ShellState(string preferencesPath, ShellDemo? demo, IReadOnlyList<ToolsBrand> brands, Func<ToolsEnvironment, IAuthBackend>? auth = null)
    {
        _auth = auth ?? (environment => new CoreAuthBackend(environment, SecureStores.Create(environment.StoreName)));
        _preferencesPath = preferencesPath;
        Demo = demo;
        Brands = brands;
        Preferences = demo?.Preferences ?? ToolsPreferences.Load(preferencesPath);
        // One that is not offered (any more) opens the first instead, with that brand's own sign-in and files
        Brand = Brands.FirstOrDefault(b => b.Id == (Preferences.Brand ?? ToolsBrand.DefaultId)) ?? Brands[0];
        BrandPreferences = PreferencesOf(Brand);
        Session = CreateSession(Brand.Open(BrandPreferences.Environment));
    }

    public static ShellState Current { get; private set; } = null!;

    public static ShellState Start(string preferencesPath, ShellDemo? demo) => Current = new ShellState(preferencesPath, demo);

    /// <summary>The app's: language, theme, navigation, the open brand.</summary>
    public ToolsPreferences Preferences { get; }

    /// <summary>The brands staff can choose from.</summary>
    public IReadOnlyList<ToolsBrand> Brands { get; }

    /// <summary>The open brand: everything on screen and every import is its own.</summary>
    public ToolsBrand Brand { get; private set; }

    /// <summary>There is a choice of brand, so the open one is named on every screen and in every question. With one brand nothing is.</summary>
    public bool ShowsBrand => Brands.Count > 1;

    /// <summary>The open brand's name in the app's language, or null while there is no choice of brand.</summary>
    public string? ShownBrand => ShowsBrand ? Brand.Name(Preferences.Language) : null;

    /// <summary>What was chosen for the open brand's imports. Al Ummah Now's are in the app's own preferences, as they always were.</summary>
    public BrandPreferences BrandPreferences { get; private set; }

    /// <summary>Where the folder scanner keeps the open brand's scans and watches; null: where they always were.</summary>
    public string? ScannerDataDirectory => Brand.IsDefault ? null : Path.GetDirectoryName(BrandPreferencesPath(Brand));

    /// <summary>Set by the app: turns the folder scanner off (true when it was on), and on again for the brand that is open then.</summary>
    internal (Func<Task<bool>> Stop, Func<Task> Start)? Scanner { get; set; }

    public ToolsSession Session { get; private set; }
    public ShellDemo? Demo { get; }

    /// <summary>The session changed state, or another environment's session replaced it</summary>
    public event EventHandler? Changed;

    /// <summary>The language changed: the shell is rebuilt so every x:Uid string reloads</summary>
    public event EventHandler? LanguageChanged;

    public event EventHandler? ThemeChanged;

    public static void ApplyLanguage(string language)
    {
        Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride = language;
        var culture = new CultureInfo(language);
        CultureInfo.CurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
    }

    /// <summary>
    /// The text font for Arabic. Uno's Skia text splits a line wherever the font changes and lays each piece out on its
    /// own, so Arabic needs one font that carries Arabic letters and Latin punctuation alike, or every full stop lands
    /// at the wrong end of the line. Windows draws text natively, so the system font stays there.
    /// </summary>
    public static FontFamily? TextFontFor(string language) =>
#if HAS_UNO
        language == "ar" ? new FontFamily("ms-appx:///Assets/Fonts/IBMPlexSansArabic.ttf") : null;
#else
        null;
#endif

    public void RefreshDeviceLanguage()
    {
        if (Demo != null) return;
        var previous = Preferences.Language;
        Preferences.PrimaryLanguage = AppLanguage.Primary();
        if (previous == Preferences.Language) return;
        ApplyLanguage(Preferences.Language);
        LanguageChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetLanguage(string language)
    {
        if (Preferences.LanguageChoice == language) return;
        Preferences.Language = language;
        Save();
        ApplyLanguage(Preferences.Language);
        LanguageChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The whisper model chosen on the Import page (TA-13), kept for next time.</summary>
    public void SetSpeechModel(string id)
    {
        if (BrandPreferences.SpeechModel == id) return;
        BrandPreferences.SpeechModel = id;
        Save();
    }

    /// <summary>"Encode on this computer" on the Import page (TA-12), kept for next time.</summary>
    public void SetEncodeHere(bool here)
    {
        if (BrandPreferences.EncodeHere == here) return;
        BrandPreferences.EncodeHere = here;
        Save();
    }

    /// <summary>"Use hardware encoding (experimental)" in Settings: read at each encoder pick, so it holds from the next file.</summary>
    public void SetHardwareEncoding(bool on)
    {
        if (BrandPreferences.HardwareEncoding == on) return;
        BrandPreferences.HardwareEncoding = on;
        Save();
    }

    /// <summary>Opt-in setting: attach scrubbed diagnostic logs to failed error reports.</summary>
    public void SetSendDiagnosticLogs(bool send)
    {
        if (BrandPreferences.SendDiagnosticLogs == send) return;
        BrandPreferences.SendDiagnosticLogs = send;
        Save();
    }

    public void SetNavigationCollapsed(bool collapsed)
    {
        if (Preferences.NavigationCollapsed == collapsed) return;
        Preferences.NavigationCollapsed = collapsed;
        Save();
    }

    public void SetTheme(ToolsTheme theme)
    {
        Preferences.Theme = theme;
        Save();
        ThemeChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Each environment keeps its own sign-in: switching restores that environment's.</summary>
    public async Task SwitchEnvironmentAsync(ToolsEnvironmentKind kind)
    {
        if (Session.Environment.Kind == kind || Brand.Find(kind) is not { } environment) return;
        BrandPreferences.Environment = kind;
        Save();
        await OpenAsync(environment);
    }

    /// <summary>Each brand keeps its own sign-in, queue, work files and settings: switching opens that brand's, in the environment it was left in.</summary>
    public async Task SwitchBrandAsync(string id)
    {
        if (Brand.Id == id || Brands.FirstOrDefault(b => b.Id == id) is not { } brand) return;
        var scanner = Scanner;
        // Off before the brand changes: it has the old brand's folder open
        var scanning = scanner is { } running && await running.Stop();
        Brand = brand;
        BrandPreferences = PreferencesOf(brand);
        Preferences.Brand = brand.IsDefault ? null : brand.Id;
        Save();
        await OpenAsync(brand.Open(BrandPreferences.Environment));
        // Not waited for: a slow start would hold up the next switch or sign-out
        if (scanning) _ = scanner!.Value.Start();
    }

    private async Task OpenAsync(ToolsEnvironment environment)
    {
        var old = Session;
        old.Changed -= OnSessionChanged;
        old.CancelSignIn();
        Session = CreateSession(environment);
        old.Dispose();
        Changed?.Invoke(this, EventArgs.Empty);
        await Session.RestoreAsync();
    }

    private string BrandPreferencesPath(ToolsBrand brand) => ToolsBrand.PathFor(brand.Id, _preferencesPath);

    private BrandPreferences PreferencesOf(ToolsBrand brand) =>
        brand.IsDefault ? Preferences : Demo is not null ? new BrandPreferences() : BrandPreferences.LoadBrand(BrandPreferencesPath(brand));

    private ToolsSession CreateSession(ToolsEnvironment environment)
    {
        var page = (En: "Signed in. You can close this tab and go back to Al Ummah Now Tools.", Ar: "تم تسجيل الدخول. يمكنك إغلاق هذا التبويب والعودة إلى أدوات الأمة الآن.");
        ToolsSession session = Demo is { } demo
            ? new ToolsSession(environment, demo.Auth, new AdminApiClient(environment.AdminApi, demo.Api), demo.Browser, page)
            : new ToolsSession(environment, _auth(environment), new AdminApiClient(environment.AdminApi), new ShellBrowserLauncher(), page);
        session.Changed += OnSessionChanged;
        return session;
    }

    private void OnSessionChanged(object? sender, EventArgs e) => Changed?.Invoke(this, EventArgs.Empty);

    private void Save()
    {
        if (Demo != null) return;
        try
        {
            Preferences.Save(_preferencesPath);
            if (!Brand.IsDefault) BrandPreferences.Save(BrandPreferencesPath(Brand));
        }
        catch (IOException ex)
        {
            Serilog.Log.Warning(ex, "[Shell] Could not save preferences");
        }
    }
}

/// <summary>
/// Screenshots and UI tests: a fake sign-in, nothing sent anywhere (<c>TOOLS_DEMO=1</c>).
/// <c>TOOLS_DEMO_STATE</c> picks the screen: <c>signed-out</c>, <c>signing-in</c>, <c>failed</c>,
/// <c>checking</c>, <c>not-staff</c>, <c>unreachable</c> or <c>staff</c> (the default). <c>TOOLS_DEMO_ROLE=super_admin</c>
/// signs in a super admin (social sources), else an admin.
/// </summary>
public sealed class ShellDemo
{
    public ShellDemo(ToolsPreferences preferences, string state)
    {
        Preferences = preferences;
        State = state;
        Auth = new DemoAuth(signedIn: state is "checking" or "not-staff" or "unreachable" or "staff", staff: state != "not-staff", offline: state == "offline");
        Api = new DemoApi(state);
        Browser = new DemoBrowser(redirects: state is not ("signing-in" or "failed"));
    }

    public string State { get; }

    public ToolsPreferences Preferences { get; }
    internal DemoAuth Auth { get; }
    internal DemoApi Api { get; }
    internal IBrowserLauncher Browser { get; }

    /// <summary>Brings the session to the screen asked for</summary>
    public async Task DriveAsync(ToolsSession session)
    {
        switch (State)
        {
            case "signing-in":
                _ = session.SignInAsync();
                break;
            case "offline":
                await session.SignInAsync();
                break;
            case "failed":
                var signIn = session.SignInAsync();
                await Task.Delay(200);
                session.CancelSignIn();
                await signIn;
                break;
            default:
                await session.RestoreAsync();
                break;
        }
    }

    public static ShellDemo? FromEnvironment()
    {
        if (Environment.GetEnvironmentVariable("TOOLS_DEMO") != "1") return null;
        var prefs = new ToolsPreferences
        {
            PrimaryLanguage = Environment.GetEnvironmentVariable("TOOLS_DEMO_LANG") ?? "en",
            NavigationCollapsed = Environment.GetEnvironmentVariable("TOOLS_DEMO_NAV") == "collapsed",
            Theme = Environment.GetEnvironmentVariable("TOOLS_DEMO_THEME") == "light" ? ToolsTheme.Light : ToolsTheme.Dark,
            Environment = Enum.TryParse<ToolsEnvironmentKind>(Environment.GetEnvironmentVariable("TOOLS_DEMO_ENV"), true, out var e) ? e : ToolsEnvironmentKind.Production,
        };
        // Screenshot runs never launch the folder scanner
        return new ShellDemo(prefs, Environment.GetEnvironmentVariable("TOOLS_DEMO_STATE") ?? "staff");
    }

    internal sealed class DemoAuth : IAuthBackend
    {
        private ToolsAccount? _account;

        private readonly ToolsAccount _person;

        private readonly bool _offline;

        public DemoAuth(bool signedIn, bool staff, bool offline)
        {
            _offline = offline;
            _person = staff ? Staff : Visitor;
            _account = signedIn ? _person : null;
        }

        private static readonly ToolsAccount Staff = new("usr_demo", "mariam.haddad@mail.alummahnow.net", DemoScannerClient.LongNames ? "Mariam bint Abdurrahman al-Haddad al-Azhari" : "Mariam Haddad");
        private static readonly ToolsAccount Visitor = new("usr_visitor", "yusuf.rahman@mail.alummahnow.net", "Yusuf Rahman");

        public string BeginLogin(string redirectUri) => "https://auth.example/authorize?redirect_uri=" + Uri.EscapeDataString(redirectUri);
        public Task<ToolsAccount> CompleteLoginAsync(string redirect) =>
            _offline ? Task.FromException<ToolsAccount>(new AlUmmahNow.Core.AunException.Network("demo: offline")) : Task.FromResult(_account = _person);
        public ToolsAccount? Active() => _account;
        public Task<string?> AccessTokenAsync() => Task.FromResult(_account == null ? null : "demo");

        public Task SignOutAsync(string userId)
        {
            _account = null;
            return Task.CompletedTask;
        }

        public void Dispose()
        {
        }
    }

    internal sealed class DemoApi : HttpMessageHandler
    {
        private readonly string _state;

        public DemoApi(string state) => _state = state;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (_state == "checking") await Task.Delay(Timeout.Infinite, cancellationToken);
            if (_state == "unreachable") throw new HttpRequestException("demo: admin API down");
            if (_state == "not-staff") return new HttpResponseMessage(HttpStatusCode.Forbidden);
            if (request.RequestUri?.AbsolutePath == "/api/widgets/summary")
            {
                switch (Widgets.WidgetDemo.State)
                {
                    case "loading": await Task.Delay(Timeout.Infinite, cancellationToken); break;
                    case "offline": throw new HttpRequestException("demo: no connection");
                    case "missing": return new HttpResponseMessage(HttpStatusCode.NotFound);
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Widgets.WidgetDemo.Summary(Widgets.WidgetDemo.State, DateTimeOffset.Now, request.RequestUri.Query), Encoding.UTF8, "application/json") };
            }
            // TOOLS_DEMO_ROLE=super_admin: the account also manages social sources (TA-13)
            var superAdmin = Environment.GetEnvironmentVariable("TOOLS_DEMO_ROLE") == "super_admin";
            var me = "{\"success\":true,\"result\":{\"userId\":\"usr_demo\",\"email\":\"mariam.haddad@mail.alummahnow.net\",\"roles\":[\"" + (superAdmin ? "super_admin" : "admin") +
                "\"],\"permissions\":[\"imports:manage\"" + (superAdmin ? ",\"import_sources:manage\"" : "") +
                "],\"contentPermissions\":[\"channels:manage\",\"users:manage\"" + (superAdmin ? ",\"channels:transfer\"" : "") + "]}}";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(me, Encoding.UTF8, "application/json") };
        }
    }

    /// <summary>Plays the browser by calling the app's loopback redirect at once</summary>
    private sealed class DemoBrowser : IBrowserLauncher
    {
        private readonly bool _redirects;

        public DemoBrowser(bool redirects) => _redirects = redirects;

        public void Open(Uri uri)
        {
            if (!_redirects) return;
            var redirect = System.Web.HttpUtility.ParseQueryString(uri.Query)["redirect_uri"];
            if (redirect == null) return;
            _ = Task.Run(async () =>
            {
                await Task.Delay(400);
                using var http = new HttpClient();
                await http.GetAsync(redirect + "?code=demo&state=demo");
            });
        }
    }
}
