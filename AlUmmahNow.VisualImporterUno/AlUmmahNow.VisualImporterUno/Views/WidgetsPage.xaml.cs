using AlUmmahNow.ToolsCore.Widgets;
using AlUmmahNow.VisualImporterUno.Shell;
using AlUmmahNow.VisualImporterUno.Widgets;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace AlUmmahNow.VisualImporterUno.Views;

/// <summary>The desktop widgets: add, remove and preview each, and how they look and behave. Every choice applies at once.</summary>
public sealed partial class WidgetsPage : Page
{
    private readonly WidgetService _widgets;
    private readonly List<WidgetCard> _cards = [];
    private readonly List<(ToggleSwitch Switch, Func<WidgetBoard, bool> Value, Func<WidgetBoard, bool> Enabled)> _switches = [];
    private readonly Button _placeAgain;
    private readonly Dictionary<WidgetLayout, Image> _screens = [];
    private object? _drawn;
    private static readonly (string Title, WidgetKind[] Kinds)[] Sorted =
    [
        ("Watch", [WidgetKind.Attention, WidgetKind.Health, WidgetKind.Live, WidgetKind.Jobs]),
        ("Audience", [WidgetKind.Users, WidgetKind.Visits, WidgetKind.Playback, WidgetKind.Videos]),
        ("Money", [WidgetKind.Content, WidgetKind.Newsletter, WidgetKind.Costs, WidgetKind.Cloud]),
    ];
    // On until the first Show: building the slider moves it, and that is not the user's choice
    private bool _showing = true;

    public WidgetsPage()
    {
        _widgets = WidgetService.Current ?? throw new InvalidOperationException("The widgets have not started");
        InitializeComponent();
        StartTitle.Text = Loc.Get("Widgets_StartTitle");
        StartHint.Text = Loc.KeepLastWords(Loc.Get("Widgets_StartHint"));
        AppliedText.Text = Loc.Get("Widgets_Layout_Done");
        UndoButton.Content = Loc.Get("Widgets_Layout_Undo");
        foreach (var layout in Enum.GetValues<WidgetLayout>()) Layouts.Children.Add(LayoutChoice(layout));
        InColumns(Layouts);
        foreach (var (title, kinds) in Sorted)
        {
            Groups.Children.Add(new TextBlock { Text = Loc.Get("Widgets_Group_" + title), Style = (Style)Application.Current.Resources["ToolsCardTitle"], Margin = new Thickness(0, 8, 0, 0) });
            var group = new Grid { ColumnSpacing = 16, RowSpacing = 16 };
            foreach (var kind in kinds)
            {
                var card = new WidgetCard(_widgets, kind);
                _cards.Add(card);
                group.Children.Add(card);
            }
            InColumns(group);
            Groups.Children.Add(group);
        }
        PaceLabel.Text = Loc.Get("Widgets_PaceTitle");
        PaceLink.Content = Loc.Get("Widgets_PaceLink");
        AutomationProperties.SetName(PaceLink, PaceLabel.Text + ". " + Loc.Get("Widgets_PaceLink"));
        LookTitle.Text = Loc.Get("Widgets_LookTitle");
        OpacityLabel.Text = Loc.Get("Widgets_Opacity");
        OpacityHint.Text = Loc.Get("Widgets_OpacityHint");
        PanelOpacity.Minimum = WidgetBoard.LeastOpacity;
        AutomationProperties.SetName(PanelOpacity, OpacityLabel.Text + ". " + OpacityHint.Text);
        Switch("Shown", b => !b.Hidden, on => _widgets.Set(WidgetSwitch.Hidden, !on), b => b.Widgets.Count > 0);
        Switch("Lock", b => b.Locked, on => _widgets.Set(WidgetSwitch.Locked, on));
        Switch("ClickThrough", b => b.ClickThrough, on => _widgets.Set(WidgetSwitch.ClickThrough, on), b => b.Locked);
        Switch("OnTop", b => b.OnTop, on => _widgets.Set(WidgetSwitch.OnTop, on));
        Startup();
        _placeAgain = new Button { Content = Loc.Get("Widgets_PlaceAgain"), Style = (Style)Application.Current.Resources["ToolsSecondaryButton"] };
        _placeAgain.Click += (_, _) => _widgets.PlaceAgain();
        Choices.Children.Add(_placeAgain);
        TipsTitle.Text = Loc.Get("Widgets_TipsTitle");
        foreach (var tip in new[] { "Widgets_Tip1", "Widgets_Tip4", "Widgets_Tip2", "Widgets_Tip3" })
            Tips.Children.Add(new TextBlock { Text = Loc.KeepLastWords(Loc.Get(tip)), Style = (Style)Application.Current.Resources["ToolsMuted"] });

        Loaded += (_, _) =>
        {
            _widgets.Changed += OnChanged;
            _widgets.PageOpen(true);
            Show();
        };
        Unloaded += (_, _) =>
        {
            _widgets.Changed -= OnChanged;
            _widgets.PageOpen(false);
        };
        ActualThemeChanged += (_, _) => Show();
    }

    private void OnChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(Show);

    private void Show()
    {
        _showing = true;
        try
        {
            var scene = _widgets.Scene;
            var dark = ActualTheme == ElementTheme.Dark;
            foreach (var card in _cards) card.Show(scene, dark);
            Screens(scene, dark);
            Applied.Visibility = _widgets.CanUndo ? Visibility.Visible : Visibility.Collapsed;
            PaceNow.Text = Loc.Get("Widgets_Pace_" + scene.Pace);
            _widgets.Read(board =>
            {
                PanelOpacity.Value = board.Opacity;
                OpacityValue.Text = Loc.Percent(board.Opacity);
                foreach (var (toggle, value, enabled) in _switches) (toggle.IsOn, toggle.IsEnabled) = (value(board), enabled(board));
                _placeAgain.IsEnabled = board.Widgets.Count > 0;
                return 0;
            });
        }
        finally
        {
            _showing = false;
        }
    }

    // ---- Ready layouts ----

    private StackPanel LayoutChoice(WidgetLayout layout)
    {
        var resources = Application.Current.Resources;
        var picture = _screens[layout] = new Image { Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform, FlowDirection = FlowDirection.LeftToRight };
        var name = Loc.Get("Widgets_Layout_" + layout);
        AutomationProperties.SetName(picture, name);
        var use = new Button { Content = Loc.Get("Widgets_Layout_Use"), Style = (Style)resources["ToolsPrimaryButton"] };
        AutomationProperties.SetName(use, Loc.Format("Widgets_Layout_UseName", name));
        use.Click += (_, _) => _widgets.Apply(layout);
        return new StackPanel
        {
            Spacing = 10,
            Children =
            {
                new Border { CornerRadius = new CornerRadius(10), Child = picture },
                new StackPanel { Spacing = 2, Children = { new TextBlock { Text = name, Style = (Style)resources["ToolsCardTitle"], FontSize = 18 }, new TextBlock { Text = Loc.KeepLastWords(Loc.Get($"Widgets_Layout_{layout}About")), Style = (Style)resources["ToolsBody"] } } },
                use,
            },
        };
    }

    private void Screens(WidgetScene scene, bool dark)
    {
        var drawn = (scene.Snapshot with { Refreshing = false }, scene.PicturesCome, scene.Opacity, scene.Environment, dark);
        if (drawn.Equals(_drawn)) return;
        _drawn = drawn;
        var now = DateTimeOffset.Now;
        // Half the width of the page at 200%
        const float scale = 0.4f;
        foreach (var (layout, image) in _screens)
        {
            using var picture = WidgetScreenPicture.Draw(WidgetCard.Wall(dark), layout, e => scene.Face(e.Kind, e.Size, now), new WidgetLook(dark, scene.Opacity, Pictures: scene.Pictures), scale);
            image.Source = WidgetCard.Bitmap(picture);
        }
    }

    /// <summary>Two beside each other where there is room, of the same height; otherwise one under the other.</summary>
    private static void InColumns(Grid grid)
    {
        void Lay(int columns)
        {
            if (grid.ColumnDefinitions.Count == columns) return;
            grid.ColumnDefinitions.Clear();
            grid.RowDefinitions.Clear();
            for (var i = 0; i < columns; i++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (var i = 0; i < (grid.Children.Count + columns - 1) / columns; i++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (var i = 0; i < grid.Children.Count; i++)
            {
                Grid.SetColumn((FrameworkElement)grid.Children[i], i % columns);
                Grid.SetRow((FrameworkElement)grid.Children[i], i / columns);
            }
        }
        Lay(1);
        grid.SizeChanged += (_, e) => Lay(e.NewSize.Width >= 800 ? 2 : 1);
    }

    private void Undo_Click(object sender, RoutedEventArgs e) => _widgets.Undo();

    private void Pace_Click(object sender, RoutedEventArgs e) => _widgets.OpenPage(widgets: false);

    private void Opacity_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (!_showing && _widgets is not null) _widgets.SetOpacity((int)e.NewValue);
    }

    private void Startup()
    {
        // The registry is the only record of it: Windows' own Startup page changes the same entry
        var on = OperatingSystem.IsWindows() && StartWithWindows.On;
        TextBlock? hint = null;
        hint = Switch("Startup", _ => on, asked =>
        {
            if (OperatingSystem.IsWindows() && ShellState.Current.Demo is null && !StartWithWindows.Set(asked))
            {
                hint!.Text = Loc.Get("Widgets_StartupRefused");
                DispatcherQueue.TryEnqueue(Show);
                return;
            }
            on = asked;
        }, b => on || b.Widgets.Count > 0);
    }

    /// <summary>A line with what it is, what it does, and its switch. Returns the second line.</summary>
    private TextBlock Switch(string key, Func<WidgetBoard, bool> value, Action<bool> set, Func<WidgetBoard, bool>? enabled = null)
    {
        var resources = Application.Current.Resources;
        var name = new TextBlock { Text = Loc.Get("Widgets_" + key), Style = (Style)resources["ToolsBody"] };
        var hint = new TextBlock { Text = Loc.KeepLastWords(Loc.Get($"Widgets_{key}Hint")), Style = (Style)resources["ToolsMuted"] };
        var toggle = new ToggleSwitch { OnContent = "", OffContent = "", MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(toggle, name.Text + ". " + hint.Text);
        toggle.Toggled += (_, _) => { if (!_showing) set(toggle.IsOn); };
        var line = new Grid { ColumnSpacing = 16, ColumnDefinitions = { new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }, new ColumnDefinition { Width = GridLength.Auto } } };
        var words = new StackPanel { Spacing = 2, Children = { name, hint } };
        Grid.SetColumn(toggle, 1);
        line.Children.Add(words);
        line.Children.Add(toggle);
        Choices.Children.Add(line);
        _switches.Add((toggle, value, enabled ?? (_ => true)));
        return hint;
    }
}
