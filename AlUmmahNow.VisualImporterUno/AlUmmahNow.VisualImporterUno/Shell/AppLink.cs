namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>
/// A place in the app: a page by its key (<see cref="WorkspaceView"/>), and the part of it that is shown, by its x:Name on that
/// page ("Settings/EncodingCard"). On the Guide page the part is the id of a topic. AppLinkTests checks that each one leads somewhere.
/// </summary>
public readonly record struct AppLink(string Page, string? Part = null)
{
    /// <summary>The page whose parts are topics</summary>
    public const string Guide = "Guide";

    public static AppLink Parse(string text) => text.Split('/', 2) is [var page, var part] ? new(page, part) : new(text);

    public override string ToString() => Part is null ? Page : Page + "/" + Part;

    /// <summary>The page is in this account's and this computer's menu.</summary>
    public bool Exists => (App.Current.MainWindow as MainWindow)?.Has(Page) == true;

    /// <summary>In the window of the app; false when the page is not in this account's or this computer's menu.</summary>
    public bool Open() => (App.Current.MainWindow as MainWindow)?.Open(this) == true;
}
