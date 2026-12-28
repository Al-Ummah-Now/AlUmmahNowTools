using AlUmmahNow.ToolsCore.Widgets;
using AlUmmahNow.VisualImporterUno.Shell;
using AlUmmahNow.VisualImporterUno.Widgets;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace AlUmmahNow.VisualImporterUno.Views;

/// <summary>Which monitor the widgets are on: a picture of them as they stand, numbered, and the same as a list of choices.</summary>
internal sealed partial class ScreenChoice : UserControl
{
    // Under this the list goes below the picture
    private const double Beside = 640;
    private readonly WidgetService _widgets;
    private readonly List<(string? Id, RadioButton Button)> _choices = [];
    private object? _listed, _drawn;
    private bool _showing;

    public ScreenChoice(WidgetService widgets)
    {
        _widgets = widgets;
        InitializeComponent();
        Title.Text = Loc.Get("Widgets_Screen_Title");
        Hint.Text = Loc.KeepLastWords(Loc.Get("Widgets_Screen_Hint"));
        NumbersButton.Content = Loc.Get("Widgets_Screen_Numbers");
        Parts.SizeChanged += (_, e) =>
        {
            var beside = e.NewSize.Width >= Beside;
            Grid.SetColumn(Words, beside ? 1 : 0);
            Grid.SetRow(Words, beside ? 0 : 1);
            Grid.SetColumnSpan(Words, beside ? 1 : 2);
            Grid.SetColumnSpan(PictureFrame, beside ? 1 : 2);
            Parts.RowSpacing = beside ? 0 : 14;
        };
        ActualThemeChanged += (_, _) => _drawn = null;
    }

    /// <param name="target">Where the widgets are now: the chosen one, or the main one while that is away</param>
    internal void Show(WidgetScene scene, ScreenArea target)
    {
        var away = WidgetScreens.Away(scene.Screen, scene.Screens);
        List(scene.Screens, away ? scene.Screen : null);
        var chosen = away ? scene.Screen : WidgetScreens.Find(scene.Screen, scene.Screens)?.Id;
        _showing = true;
        foreach (var (id, button) in _choices) if (id == chosen) button.IsChecked = true;
        _showing = false;
        Draw(scene.Screens, target);
        var note = _widgets.ScreenNote();
        Note.Visibility = note is null ? Visibility.Collapsed : Visibility.Visible;
        var words = note is null ? "" : Loc.KeepLastWords(note);
        if (Note.Text != words) Note.Text = words;
    }

    private void List(IReadOnlyList<ScreenArea> screens, string? away)
    {
        // Made anew only for other monitors: a choice that has the keyboard keeps it
        var listed = string.Join(';', screens) + away;
        if (listed.Equals(_listed)) return;
        _listed = listed;
        var focused = XamlRoot is { } root && FocusManager.GetFocusedElement(root) is RadioButton held && _choices.Any(c => c.Button == held);
        _choices.Clear();
        Choices.Children.Clear();
        Add(null, Loc.Get("Widgets_Screen_Main"), Loc.Get("Widgets_Screen_MainAbout"));
        foreach (var screen in screens) Add(screen.Id, Monitors.Numbered(screen), Monitors.About(screen));
        if (away is not null) Add(away, _widgets.Read(b => b.ScreenName) is { Length: > 0 } name ? name : Loc.Get("Widgets_Screen_Yours"), Loc.Get("Widgets_Screen_NotConnected"));
        if (focused) DispatcherQueue.TryEnqueue(() => _choices.FirstOrDefault(c => c.Button.IsChecked == true).Button?.Focus(FocusState.Programmatic));
    }

    private void Add(string? id, string name, string about)
    {
        var resources = Application.Current.Resources;
        var button = new RadioButton
        {
            GroupName = "widgets-screen",
            Content = new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = name, Style = (Style)resources["ToolsBody"], Foreground = (Brush)resources["FanousTextPrimaryBrush"] },
                    new TextBlock { Text = about, Style = (Style)resources["ToolsMuted"], TextWrapping = TextWrapping.Wrap },
                },
            },
        };
        AutomationProperties.SetName(button, name + WidgetFaces.Comma + about);
        button.Checked += (_, _) => { if (!_showing) _widgets.ChooseScreen(id); };
        _choices.Add((id, button));
        Choices.Children.Add(button);
    }

    private void Draw(IReadOnlyList<ScreenArea> screens, ScreenArea target)
    {
        var drawn = string.Join(';', screens) + "|" + target.Id;
        if (drawn.Equals(_drawn)) return;
        _drawn = drawn;
        Picture.Children.Clear();
        var resources = Application.Current.Resources;
        // Real monitors touch each other; a little less than their size leaves a line between them
        const double apart = 2;
        foreach (var (screen, x, y, width, height) in WidgetScreens.Picture(screens, Picture.Width, Picture.Height))
        {
            var here = screen == target;
            var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
            words.Children.Add(new TextBlock
            {
                Text = Loc.Number(screen.Number), FontSize = Math.Clamp(height * 0.34, 14, 34), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = (Brush)resources["FanousTextPrimaryBrush"],
            });
            if (screen.Primary && height > 64 && width > 64)
                words.Children.Add(new TextBlock { Text = Loc.Get("Widgets_Screen_IsMain"), Style = (Style)resources["ToolsMuted"], HorizontalAlignment = HorizontalAlignment.Center });
            var tile = new Border
            {
                Width = Math.Max(1, width - 2 * apart), Height = Math.Max(1, height - 2 * apart), CornerRadius = new CornerRadius(6), Child = words,
                Background = (Brush)resources["FanousSurfaceRaisedBrush"], BorderThickness = new Thickness(here ? 3 : 1), BorderBrush = (Brush)resources[here ? "FanousPrimaryBrush" : "FanousOutlineBrush"],
            };
            ToolTipService.SetToolTip(tile, Monitors.Named(screen));
            tile.Tapped += (_, _) =>
            {
                if (_choices.FirstOrDefault(c => c.Id == screen.Id).Button is { } button) button.IsChecked = true;
            };
            Canvas.SetLeft(tile, x + apart);
            Canvas.SetTop(tile, y + apart);
            Picture.Children.Add(tile);
        }
    }

    private void Numbers_Click(object sender, RoutedEventArgs e) => _widgets.ShowNumbers();
}
