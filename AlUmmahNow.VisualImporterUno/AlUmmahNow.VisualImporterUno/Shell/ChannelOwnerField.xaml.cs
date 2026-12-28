using System.ComponentModel;
using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.VisualImporterUno.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>The owner of a new channel, in its dialog: who it is now, a box that finds somebody else, and what went wrong.</summary>
public sealed partial class ChannelOwnerField : UserControl
{
    public ChannelOwnerPicker Picker { get; }

    public ChannelOwnerField(ChannelOwnerPicker picker)
    {
        Picker = picker;
        InitializeComponent();
        SuggestionsUnderBox.Attach(Box);
        SuggestionBoxes.Attach(Box, picker.Search, picker.Choose);
        AutomationProperties.SetName(Box, Loc.Get("Import_OwnerSearchName"));
        AutomationProperties.SetName(Will, picker.Spoken);
        picker.PropertyChanged += Changed;
        Unloaded += (_, _) => picker.PropertyChanged -= Changed;
    }

    /// <summary>An email or handle reads left to right in both languages, on the side of the lines around it.</summary>
    public static FlowDirection ContactFlow(string? contact) =>
        Loc.IsArabic && !(contact?.Contains('@') ?? false) ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;

    /// <summary>
    /// What the box holds right now, before the channel is made. Its TextChanged comes a moment later: Create pressed at once
    /// would pass a name nobody was chosen for, and the channel would be the admin's.
    /// </summary>
    internal void TakeTyped() => Picker.Typed = Inner()?.Text ?? Box.Text;

    internal void FocusBox() => Box.Focus(FocusState.Keyboard);

    /// <summary>Demo frames: a name typed into the box, looked up as if by hand.</summary>
    internal void DemoType(string text)
    {
        Box.Text = text;
        FocusBox();
        if (Inner() is { } typed) typed.Select(typed.Text.Length, 0);
    }

    /// <summary>Demo frames: a person chosen, with their name left in the box as after a click in the list.</summary>
    internal void DemoChoose(ChannelOwner owner)
    {
        Picker.Choose(owner);
        Box.Text = Picker.Name;
    }

    /// <summary>Demo frames: a name typed and left, nobody chosen.</summary>
    internal void DemoLeave(string text) => Box.Text = text;

    private void Changed(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ChannelOwnerPicker.Spoken)) return;
        AutomationProperties.SetName(Will, Picker.Spoken);
        FrameworkElementAutomationPeer.FromElement(Will)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void Box_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        Picker.Typed = Box.Text;
        // The value starts at the box's start edge, the right in Arabic, also a Latin name or an email
        if (Loc.IsArabic && Inner() is { } typed) BoxAlignment.Set(typed, TextAlignment.Start);
    }

    /// <summary>
    /// Where it is narrow, what stands beside a person (the button of the card, the mark of a row) goes under them: a name or
    /// an email would have no room left.
    /// </summary>
    private void Person_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (((Grid)sender).Children[^1] is not FrameworkElement beside) return;
        var under = e.NewSize.Width < 380;
        Grid.SetRow(beside, under ? 1 : 0);
        Grid.SetColumn(beside, under ? 1 : 2);
        beside.Margin = new Thickness(0, under ? 6 : 0, 0, 0);
    }

    private void Self_Click(object sender, RoutedEventArgs e)
    {
        Box.Text = "";
        Picker.ChooseSelf();
        // The button goes with the choice
        Box.Focus(FocusState.Programmatic);
    }

    private TextBox? Inner() => Find(Box);

    private static TextBox? Find(DependencyObject parent)
    {
        for (var i = 0; i < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(parent, i);
            if ((child as TextBox ?? Find(child)) is { } match) return match;
        }
        return null;
    }
}
