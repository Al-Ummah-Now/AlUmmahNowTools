using AlUmmahNow.VisualImporterUno.ViewModels;
using AlUmmahNow.VisualImporterUno.Views;
using Microsoft.UI.Xaml.Controls;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>
/// Pictures and a check of coming back to a page, demo only: with <c>TOOLS_DEMO_AWAY=Dashboard</c> the page of <c>TOOLS_DEMO_PAGE</c>
/// is filled in, that other page is opened, and then the first one again. <c>TOOLS_DEMO_AWAY_LOG=file</c> writes down what was
/// chosen before leaving and after coming back, and how far down the page is (<c>TOOLS_DEMO_AWAY_SCROLL=600</c> scrolls it).
/// </summary>
internal static class DemoAway
{
    public static async void Start(WorkspaceView workspace, Frame frame, Action<WorkspaceView.ViewState> open)
    {
        if (Environment.GetEnvironmentVariable("TOOLS_DEMO") != "1" || !Enum.TryParse<WorkspaceView.ViewState>(Environment.GetEnvironmentVariable("TOOLS_DEMO_AWAY"), true, out var away)) return;
        var log = Environment.GetEnvironmentVariable("TOOLS_DEMO_AWAY_LOG");
        var page = workspace.CurrentView;
        await Task.Delay(1500);
        Fill(frame.Content);
        if (double.TryParse(Environment.GetEnvironmentVariable("TOOLS_DEMO_AWAY_SCROLL"), out var down)) Area(frame.Content)?.ChangeView(null, down, null, true);
        // What the page writes back by itself has been written
        await Task.Delay(700);
        Note("left", frame.Content);
        open(away);
        await Task.Delay(700);
        open(page);
        await Task.Delay(1500);
        Note("back", frame.Content);

        void Note(string when, object? shown)
        {
            if (log is { Length: > 0 }) File.AppendAllText(log, $"{when}\t{Chosen(shown)} | at {Area(shown)?.VerticalOffset ?? 0:0}\n");
        }
    }

    private static ScrollViewer? Area(object? page) => (page as Page)?.FindName("PageScroll") as ScrollViewer;

    private static void Fill(object? page)
    {
        switch (page)
        {
            case ImportView { ViewModel: var import }:
                import.SelectedChannel = DemoImport.Channels[1];
                import.IncludeSubfolders = true;
                import.TranslateCaptions = false;
                import.SpokenLanguageIndex = 1;
                if (import.ReviewRows.Count > 0) import.ReviewRows[0].IsSelected = false;
                break;
            case SocialSourcesPage { ViewModel: var social }:
                social.SelectedChannel = DemoImport.Channels[1];
                (social.NetworkIndex, social.ImportModeIndex, social.ScheduleIndex) = (1, 1, 1);
                (social.Address, social.Label, social.PermissionBy, social.PermissionNote) = ("name.bsky.social", "Lessons", "Ahmad", "All posts");
                break;
            case FFmpegSettingsPage { ViewModel: var video }:
                video.FFmpegPath = "/somewhere/else/ffmpeg";
                break;
        }
    }

    private static string Chosen(object? page) => page switch
    {
        ImportView { ViewModel: var i } => string.Join(" | ", i.SelectedChannel?.Id ?? "none", i.FolderPath, i.IncludeSubfolders, i.TranscribeHere, i.TranslateCaptions, i.SpokenLanguageIndex, $"{i.SelectedCount} of {i.ReviewCount}"),
        SocialSourcesPage { ViewModel: var s } => string.Join(" | ", s.SelectedChannel?.Id ?? "none", s.NetworkIndex, s.ImportModeIndex, s.ScheduleIndex, s.Address, s.Label, s.PermissionBy, s.PermissionNote),
        FFmpegSettingsPage { ViewModel: var f } => f.FFmpegPath,
        _ => page?.GetType().Name ?? "",
    };
}
