using System.ComponentModel;
using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.VisualImporterUno.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>
/// A file's tags: the tags as chips, the box the next one is typed in, and what is offered under it. The box is made
/// once and kept, and a group is drawn again only when it changed, so typing and the keyboard's place are never lost.
/// </summary>
internal sealed partial class TagField : StackPanel
{
    /// <summary>
    /// Leaving the field adds what is typed a moment later: a new row of chips must not move the button being pressed from
    /// under the pointer.
    /// </summary>
    private static readonly TimeSpan CommitAfterLeaving = TimeSpan.FromMilliseconds(300);

    private readonly TagFieldViewModel _vm;
    // More than one line, so that a pasted list keeps its line breaks until it is taken apart: a one-line box drops them
    private readonly TextBox _box = new() { AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, Tag = DialogLook.EnterDoesNothing };
    private readonly WrapRow _tags;
    private readonly Border _frame;
    private readonly LinesText _problem = new() { TextStyle = Style("ToolsMuted"), Foreground = Brush("FanousErrorTextBrush"), Visibility = Visibility.Collapsed, InPopup = true };
    // Heard, not seen: which tags were added
    private readonly TextBlock _said = new() { Width = 1, Height = 1, Opacity = 0, IsHitTestVisible = false, Margin = new Thickness(0, -9, 0, 0) };
    private readonly Group _offers;
    private readonly Group _fromVideo;
    private readonly Group _suggestions;
    private readonly DispatcherTimer _left = new() { Interval = CommitAfterLeaving };
    private IReadOnlyList<string> _drawn = Array.Empty<string>();
    private bool _shown;

    public TagField(TagFieldViewModel vm)
    {
        _vm = vm;
        Spacing = 8;
        _box.Text = vm.Text;
        AutomationProperties.SetName(_box, Loc.Get("Tags_Title"));
        AutomationProperties.SetAutomationId(_box, "TagBox");
        AutomationProperties.SetLiveSetting(_problem, AutomationLiveSetting.Assertive);
        AutomationProperties.SetLiveSetting(_said, AutomationLiveSetting.Polite);
        _offers = new Group("Tags_Offers", "Tags_AddAllOffers", () => After(vm.AddAllOffers));
        _fromVideo = new Group("Tags_FromVideo", "Tags_AddAllFromVideo", () => After(vm.AddAllFromVideo));
        _suggestions = new Group(vm.SuggestionsKey, null, null);
        Bare(_box);
        _tags = new WrapRow { Rest = _box };
        _tags.Children.Add(_box);
        _frame = new Border { Child = _tags, CornerRadius = new CornerRadius(8), Background = Brush("TextControlBackground") };
        ShowFocus(false);
        _box.GotFocus += (_, _) => ShowFocus(true);
        _box.LostFocus += (_, _) => ShowFocus(false);
        // Anywhere in the frame is the box, as in any text field
        _frame.Tapped += (_, e) =>
        {
            if (e.OriginalSource == _frame || e.OriginalSource == _tags) _box.Focus(FocusState.Pointer);
        };
        foreach (var part in new FrameworkElement[] { _frame, _problem, _said, _fromVideo.Box, _offers.Box, _suggestions.Box }) Children.Add(part);

        _box.TextChanged += (_, _) =>
        {
            if (_box.Text != _vm.Text) _vm.Type(_box.Text);
            // Its line breaks are taken out also where nothing else changed
            ShowText();
        };
        _box.PreviewKeyDown += OnKey;
        _left.Tick += (_, _) =>
        {
            _left.Stop();
            _vm.Commit();
        };
        LosingFocus += (_, e) =>
        {
            if (!IsInside(e.NewFocusedElement)) _left.Start();
        };
        GettingFocus += (_, _) => _left.Stop();
        Loaded += (_, _) =>
        {
            if (_shown) return;
            _shown = true;
            _vm.PropertyChanged += OnChanged;
            _vm.Show();
            Draw(quiet: true);
        };
        Unloaded += (_, _) =>
        {
            if (!_shown) return;
            _shown = false;
            _left.Stop();
            _vm.PropertyChanged -= OnChanged;
        };
        Draw(quiet: true);
    }

    /// <summary>For a frame of the dialog: the text as it would be typed or pasted.</summary>
    internal void Enter(string text) => _vm.Type(text);

    /// <summary>For a frame: the first offered tag's tooltip.</summary>
    internal void ShowTip()
    {
        if (_fromVideo.FirstTip is { } tip) tip.IsOpen = true;
    }

    public void FocusBox() => _box.Focus(FocusState.Programmatic);

    private void ShowText()
    {
        if (_box.Text == _vm.Text) return;
        _box.Text = _vm.Text;
        _box.Select(_box.Text.Length, 0);
    }

    private void OnChanged(object? sender, PropertyChangedEventArgs e) => Draw(quiet: false);

    /// <summary>No look of its own: the frame around the chips is the field.</summary>
    private static void Bare(TextBox box)
    {
        var clear = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        foreach (var state in new[] { "", "PointerOver", "Focused" })
        {
            box.Resources["TextControlBackground" + state] = clear;
            box.Resources["TextControlBorderBrush" + state] = clear;
        }

        box.Resources["TextControlBorderThemeThickness"] = new Thickness(0);
        box.Resources["TextControlBorderThemeThicknessFocused"] = new Thickness(0);
        box.Background = clear;
        box.BorderThickness = new Thickness(0);
        box.MinWidth = 0;
        box.MinHeight = 32;
        box.Padding = new Thickness(6, 6, 4, 4);
        // It starts beside the last chip in the page's direction, whatever language is typed
        box.TextReadingOrder = TextReadingOrder.UseFlowDirection;
        box.TextAlignment = TextAlignment.Start;
    }

    private void ShowFocus(bool isFocused)
    {
        _frame.BorderBrush = Brush(isFocused ? "FanousLinkBrush" : "FanousOutlineBrush");
        _frame.BorderThickness = new Thickness(isFocused ? 2 : 1);
        _frame.Padding = new Thickness(isFocused ? 5 : 6);
    }

    private void OnKey(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            // Never a line break, nor the dialog's button
            e.Handled = true;
            _vm.Enter();
        }
        else if (e.Key == Windows.System.VirtualKey.Back && _box.Text.Length == 0 && !e.KeyStatus.WasKeyDown)
        {
            e.Handled = true;
            _vm.RemoveLast();
        }
    }

    private bool IsInside(DependencyObject? element)
    {
        for (; element != null; element = VisualTreeHelper.GetParent(element))
            if (element == this) return true;
        return false;
    }

    /// <summary>A pressed chip goes away: the keyboard goes back to the box.</summary>
    private void After(Action act)
    {
        act();
        _box.Focus(FocusState.Programmatic);
    }

    private void Draw(bool quiet)
    {
        ShowText();
        var problem = _vm.ProblemKey is { } key ? Loc.Get(key) : "";
        if (problem != _problem.Text)
        {
            _problem.Text = problem;
            _problem.Visibility = problem.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (!quiet && problem.Length > 0) Say(_problem);
        }

        var added = _vm.Tags.Except(_drawn).ToList();
        if (!_vm.Tags.SequenceEqual(_drawn))
        {
            _drawn = _vm.Tags;
            // The box stays where it is, last: it keeps the keyboard and what is typed in it
            while (_tags.Children.Count > 1) _tags.Children.RemoveAt(0);
            for (var i = 0; i < _drawn.Count; i++) _tags.Children.Insert(i, Tag(_drawn[i]));
        }

        _box.PlaceholderText = _drawn.Count > 0 ? "" : Loc.PopupLine(Loc.Get("Tags_Placeholder"));
        _suggestions.Name(Loc.PopupLine(Loc.Get(_vm.SuggestionsKey)));

        _offers.Draw(_vm.Offers.Select(o => o.Counterpart).ToList(), false, () => _vm.Offers.Select(o => Offered(o.Counterpart, TagFieldText.Language(o),
            TagFieldText.About(o), TagFieldText.AddName(o), () => _vm.Add(o), canDismiss: true)));
        _fromVideo.Draw(_vm.FromVideo.Select(s => s.Tag + s.Source).ToList(), _vm.IsFinding, () => _vm.FromVideo.Select(s => Offered(s.Tag, "",
            TagFieldText.About(s), TagFieldText.AddName(s), () => _vm.Add(s), canDismiss: true)));
        _suggestions.Draw(_vm.Suggestions.Select(s => s.Tag).ToList(), false, () => _vm.Suggestions.Select(s => Offered(s.Tag, "",
            TagFieldText.About(s), TagFieldText.AddName(s), () => _vm.Add(s), canDismiss: false)));
        if (quiet || added.Count == 0) return;
        _said.Text = TagFieldText.Added(added);
        Say(_said);
    }

    private static void Say(FrameworkElement line) =>
        FrameworkElementAutomationPeer.FromElement(line)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);

    /// <summary>Over its chip also when the keyboard brought it, wherever the pointer is.</summary>
    private static void Tip(FrameworkElement over, string text)
    {
        var tip = new ToolTip
        {
            Content = new LinesText { Text = text, TextStyle = Style("ToolsMuted"), Foreground = Brush("FanousTextPrimaryBrush"), InPopup = true },
            Placement = Microsoft.UI.Xaml.Controls.Primitives.PlacementMode.Top,
            PlacementTarget = over,
            HorizontalOffset = 0,
            VerticalOffset = 6,
        };
        // Uno places a tip at the last pointer position, also when the keyboard opened it.
        // It reads PlacementRect as window coordinates, so the chip's own place is given at each opening.
        tip.Opened += (_, _) =>
        {
            if (over.IsLoaded) tip.PlacementRect = over.TransformToVisual(null).TransformBounds(new Windows.Foundation.Rect(0, 0, over.ActualWidth, over.ActualHeight));
        };
        ToolTipService.SetToolTip(over, tip);
    }

    private static Style Style(string key) => (Style)Application.Current.Resources[key];

    private static Brush Brush(string key) => (Brush)Application.Current.Resources[key];

    /// <summary>A tag on the item, with its remove button at the end of the app's direction, whatever the tag's is.</summary>
    private Border Tag(string tag)
    {
        var chip = Row(tag, "", new Thickness(12, 4, 0, 4));
        chip.Children.Add(End(Close(Loc.Format("Tags_Remove", tag), () => After(() => _vm.Remove(tag))), 2));
        var border = Frame(chip);
        border.Background = Brush("FanousSurfaceRaisedBrush");
        Tip(border, tag);
        return border;
    }

    /// <summary>A tag that can be added: a plus, the tag, and × where it can be dismissed.</summary>
    private Border Offered(string tag, string language, string tip, string name, Action add, bool canDismiss)
    {
        var words = Row(tag, language, new Thickness(6, 0, 0, 0));
        words.ColumnDefinitions.Insert(0, new ColumnDefinition { Width = GridLength.Auto });
        foreach (var child in words.Children.Cast<FrameworkElement>()) Grid.SetColumn(child, Grid.GetColumn(child) + 1);
        words.Children.Add(new FontIcon { Glyph = "\uE710", FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Foreground = Brush("FanousLinkBrush") });
        var button = new Button
        {
            Content = words,
            Padding = new Thickness(12, 4, canDismiss ? 6 : 12, 4),
            MinHeight = 32,
            BorderThickness = new Thickness(0),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            CornerRadius = new CornerRadius(Radius),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        AutomationProperties.SetName(button, name);
        Tip(button, tip);
        button.Click += (_, _) => After(add);
        var chip = new Grid();
        chip.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        chip.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        chip.Children.Add(button);
        if (canDismiss) chip.Children.Add(End(Close(Loc.Format("Tags_Dismiss", tag), () => After(() => _vm.Dismiss(tag))), 1));
        return Frame(chip);
    }

    // Half the height of a chip
    private const double Radius = 16;

    private static Border Frame(Grid chip) => new()
    {
        Child = chip,
        CornerRadius = new CornerRadius(Radius),
        BorderThickness = new Thickness(1),
        BorderBrush = Brush("FanousOutlineBrush"),
        Background = Brush("FanousSurfaceBrush"),
        MinHeight = 32,
    };

    /// <summary>
    /// The tag, going on in a next line where the row is too narrow, then its language. Only the tag has its own direction.
    /// </summary>
    private static Grid Row(string tag, string language, Thickness margin)
    {
        var row = new Grid { ColumnSpacing = 0 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        // An Arabic tag with punctuation, in English, is put in order for one line only: such a tag is laid out word by word
        var byWord = Loc.RightToLeftLine(tag) != tag;
        FrameworkElement text = byWord
            ? new RightToLeftText { Text = tag, TextStyle = Style("ToolsBody"), Foreground = Brush("FanousTextPrimaryBrush"), VerticalAlignment = VerticalAlignment.Center }
            : new TextBlock { Text = tag, Style = Style("ToolsBody"), Foreground = Brush("FanousTextPrimaryBrush"), TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        // The space around it is the row's: a margin on what runs the other way would change sides
        var own = new Border { Child = text, FlowDirection = !byWord && TagRules.IsRightToLeft(tag) ? FlowDirection.RightToLeft : FlowDirection.LeftToRight };
        row.Children.Add(new Border { Child = own, Margin = margin });
        if (language.Length > 0)
        {
            var named = new TextBlock { Text = language, Style = Style("ToolsMuted"), TextWrapping = TextWrapping.NoWrap, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Foreground = Brush("FanousTextMutedBrush") };
            Grid.SetColumn(named, 1);
            row.Children.Add(named);
        }

        return row;
    }

    private static T End<T>(T element, int column) where T : FrameworkElement
    {
        Grid.SetColumn(element, column);
        return element;
    }

    private static Button Close(string name, Action click)
    {
        var button = new Button
        {
            Content = new FontIcon { Glyph = "\uE711", FontSize = 10 },
            Width = 30,
            Height = 30,
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            CornerRadius = new CornerRadius(15),
        };
        AutomationProperties.SetName(button, name);
        Tip(button, name);
        button.Click += (_, _) => click();
        return button;
    }

    /// <summary>Offered tags under one heading, with "Add all" for two or more. Nothing to offer: nothing is shown.</summary>
    private sealed class Group
    {
        private readonly WrapRow _chips = new();
        private readonly TextBlock _finding = new() { Text = Loc.PopupLine(Loc.Get("Tags_Finding")), Style = Style("ToolsMuted"), VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _title;
        private readonly HyperlinkButton? _all;
        private IReadOnlyList<string>? _drawn;

        public Group(string title, string? allName, Action? addAll)
        {
            var head = new WrapRow { Spacing = 10 };
            _title = new TextBlock { Text = Loc.PopupLine(Loc.Get(title)), Style = Style("ToolsLabel") };
            head.Children.Add(_title);
            if (addAll is not null)
            {
                _all = new HyperlinkButton { Content = Loc.PopupLine(Loc.Get("Tags_AddAll")), Style = Style("ToolsLinkButton"), FontSize = 13 };
                AutomationProperties.SetName(_all, Loc.Get(allName!));
                _all.Click += (_, _) => addAll();
                head.Children.Add(_all);
            }

            head.Children.Add(_finding);
            Box.Children.Add(head);
            Box.Children.Add(_chips);
        }

        public ToolTip? FirstTip => (_chips.Children.FirstOrDefault() as Border)?.Child is Grid { Children: [Button add, ..] } ? ToolTipService.GetToolTip(add) as ToolTip : null;

        public void Name(string title) => _title.Text = title;

        public StackPanel Box { get; } = new() { Spacing = 6, Margin = new Thickness(0, 4, 0, 0) };

        public void Draw(IReadOnlyList<string> keys, bool isFinding, Func<IEnumerable<UIElement>> chips)
        {
            if (_drawn == null || !keys.SequenceEqual(_drawn))
            {
                _drawn = keys;
                _chips.Children.Clear();
                foreach (var chip in chips()) _chips.Children.Add(chip);
            }

            _finding.Visibility = isFinding ? Visibility.Visible : Visibility.Collapsed;
            _chips.Visibility = keys.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (_all != null) _all.Visibility = keys.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            Box.Visibility = keys.Count > 0 || isFinding ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}
