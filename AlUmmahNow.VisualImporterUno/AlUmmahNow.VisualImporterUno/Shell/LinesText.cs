using AlUmmahNow.VisualImporterUno.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>
/// Text of several lines, one TextBlock per line. Uno 6.5's Skia text draws a missing-glyph box where an Arabic line ends at
/// a line break (#148), so text joined with "\n" (a sentence, then a file name or the system's words on their own line) never
/// goes into one TextBlock.
/// <para>
/// In a right-to-left control, a line with no Arabic letter (Latin words, an address, a number) reads left to right from the
/// start edge; every other line takes the control's direction. Screen readers read the control as one text: its name is the
/// whole text, the line TextBlocks are hidden from them, and a live setting announces the new text.
/// </para>
/// </summary>
public sealed partial class LinesText : StackPanel
{
    public static readonly DependencyProperty TextProperty =
        DependencyProperty.Register(nameof(Text), typeof(string), typeof(LinesText), new PropertyMetadata("", (d, _) => ((LinesText)d).OnTextChanged()));

    public static readonly DependencyProperty TextStyleProperty =
        DependencyProperty.Register(nameof(TextStyle), typeof(Style), typeof(LinesText), new PropertyMetadata(null, (d, _) => ((LinesText)d).Restyle()));

    public static readonly DependencyProperty ForegroundProperty =
        DependencyProperty.Register(nameof(Foreground), typeof(Brush), typeof(LinesText), new PropertyMetadata(null, (d, _) => ((LinesText)d).Restyle()));

    public static readonly DependencyProperty IsTextSelectionEnabledProperty =
        DependencyProperty.Register(nameof(IsTextSelectionEnabled), typeof(bool), typeof(LinesText), new PropertyMetadata(false, (d, _) => ((LinesText)d).Restyle()));

    public static readonly DependencyProperty TextAlignmentProperty =
        DependencyProperty.Register(nameof(TextAlignment), typeof(TextAlignment), typeof(LinesText), new PropertyMetadata(TextAlignment.Left, (d, _) => ((LinesText)d).Restyle()));

    public static readonly DependencyProperty InPopupProperty =
        DependencyProperty.Register(nameof(InPopup), typeof(bool), typeof(LinesText), new PropertyMetadata(false, (d, _) => ((LinesText)d).Relayout()));

    private string? _ownName;

    public LinesText()
    {
        // The direction comes from the page: set here, or inherited once the control is in the tree
        RegisterPropertyChangedCallback(FlowDirectionProperty, (_, _) => Relayout());
        Loaded += (_, _) => Relayout();
    }

    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public Style? TextStyle { get => (Style?)GetValue(TextStyleProperty); set => SetValue(TextStyleProperty, value); }
    public Brush? Foreground { get => (Brush?)GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    /// <summary>Each line can be selected and copied (an address, a reference, the system's words).</summary>
    public bool IsTextSelectionEnabled { get => (bool)GetValue(IsTextSelectionEnabledProperty); set => SetValue(IsTextSelectionEnabledProperty, value); }

    /// <summary>Each line's alignment within its own direction (Left is the start edge).</summary>
    public TextAlignment TextAlignment { get => (TextAlignment)GetValue(TextAlignmentProperty); set => SetValue(TextAlignmentProperty, value); }

    /// <summary>In a dialog: Uno draws popups outside the window's layout, so each line goes through <see cref="Loc.PopupLine"/>.</summary>
    public bool InPopup { get => (bool)GetValue(InPopupProperty); set => SetValue(InPopupProperty, value); }

    /// <summary>The line TextBlocks, for tests.</summary>
    internal IEnumerable<TextBlock> Lines => Children.OfType<TextBlock>();

    protected override AutomationPeer OnCreateAutomationPeer() => new LinesTextAutomationPeer(this);

    private void OnTextChanged()
    {
        Relayout();
        var whole = SpokenName(Text);
        // The whole text is the control's name, unless the page named it
        var name = AutomationProperties.GetName(this);
        if (ReadLocalValue(AutomationProperties.NameProperty) == DependencyProperty.UnsetValue || name == _ownName)
        {
            _ownName = whole;
            AutomationProperties.SetName(this, whole);
        }
        if (whole.Length > 0 && AutomationProperties.GetLiveSetting(this) != AutomationLiveSetting.Off)
            FrameworkElementAutomationPeer.FromElement(this)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    /// <summary>What a screen reader reads: the whole text, a line each.</summary>
    internal static string SpokenName(string? text) => string.Join("\n", ShownLine.Split(text));

    /// <summary>
    /// Each line as shown: its text (put in order for a popup), and whether it reads left to right on its own. Only in a
    /// right-to-left control does a line with no Arabic letter turn left to right; other lines take the control's direction.
    /// </summary>
    internal static IReadOnlyList<(string Text, bool OwnLeftToRight)> Layout(string? text, bool rightToLeft, bool inPopup) =>
        ShownLine.Split(text).Select(line => (inPopup ? Loc.PopupLine(line) : line, rightToLeft && !ShownLine.HasArabic(line))).ToList();

    /// <summary>One TextBlock per line: the ones there are kept, and only the difference is added or removed.</summary>
    private void Relayout()
    {
        var lines = Layout(Text, FlowDirection == FlowDirection.RightToLeft, InPopup);
        while (Children.Count > lines.Count) Children.RemoveAt(Children.Count - 1);
        while (Children.Count < lines.Count)
        {
            var block = new TextBlock { TextWrapping = TextWrapping.Wrap };
            AutomationProperties.SetAccessibilityView(block, AccessibilityView.Raw);
            ApplyStyle(block);
            Children.Add(block);
        }
        for (var i = 0; i < lines.Count; i++)
        {
            var block = (TextBlock)Children[i];
            var (line, ownLeftToRight) = lines[i];
            block.Text = line;
            if (ownLeftToRight)
            {
                block.FlowDirection = FlowDirection.LeftToRight;
                block.HorizontalAlignment = HorizontalAlignment.Left;
            }
            else
            {
                block.ClearValue(FlowDirectionProperty);
                block.ClearValue(HorizontalAlignmentProperty);
            }
            block.TextAlignment = LineAlignment(TextAlignment, ownLeftToRight);
        }
    }

    /// <summary>
    /// A line's alignment. A left-to-right line in a right-to-left control keeps the control's edge: its Left (start)
    /// becomes Right, so a Latin line that wraps still lines up with the Arabic lines around it.
    /// </summary>
    internal static TextAlignment LineAlignment(TextAlignment alignment, bool ownLeftToRight) => !ownLeftToRight ? alignment : alignment switch
    {
        TextAlignment.Left => TextAlignment.Right,
        TextAlignment.Right => TextAlignment.Left,
        _ => alignment,
    };

    private void Restyle()
    {
        foreach (var block in Lines) ApplyStyle(block);
    }

    private void ApplyStyle(TextBlock block)
    {
        if (TextStyle is not null) block.Style = TextStyle;
        else block.ClearValue(StyleProperty);
        if (Foreground is not null) block.Foreground = Foreground;
        else block.ClearValue(TextBlock.ForegroundProperty);
        block.IsTextSelectionEnabled = IsTextSelectionEnabled;
        // Only a line that reads left to right on its own has a local FlowDirection
        block.TextAlignment = LineAlignment(TextAlignment, block.ReadLocalValue(FlowDirectionProperty) != DependencyProperty.UnsetValue);
    }

    private sealed partial class LinesTextAutomationPeer(LinesText owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Text;
        protected override string GetClassNameCore() => nameof(LinesText);
    }
}
