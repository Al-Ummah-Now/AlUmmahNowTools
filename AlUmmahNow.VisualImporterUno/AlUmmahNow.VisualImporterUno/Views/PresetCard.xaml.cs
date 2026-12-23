using AlUmmahNow.ToolsCore.Widgets;
using AlUmmahNow.VisualImporterUno.Shell;
using AlUmmahNow.VisualImporterUno.Widgets;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace AlUmmahNow.VisualImporterUno.Views;

/// <summary>A preset, or My layout, on the Widgets page: this computer's screen with it, what it has, and whether it is in use.</summary>
internal sealed partial class PresetCard : UserControl
{
    // Twice as wide as the card, for a screen at 200%
    private const int PictureWidth = 720;
    private readonly WidgetService _widgets;
    private readonly WidgetPreset _preset;
    private object? _drawn;

    public PresetCard(WidgetService widgets, WidgetPreset preset)
    {
        (_widgets, _preset) = (widgets, preset);
        InitializeComponent();
        Title.Text = Loc.Get("WidgetPreset_" + preset);
        AutomationProperties.SetName(Picture, Title.Text);
    }

    internal void Show(WidgetScene scene, ScreenArea screen, bool dark)
    {
        var entries = _widgets.Layout(_preset, screen);
        var used = scene.Preset == _preset && entries.Count > 0;
        Ring.BorderBrush = used ? (Brush)Application.Current.Resources["FanousPrimaryBrush"] : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        UseButton.Content = Loc.Get(used ? "Widgets_Presets_InUse" : "Widgets_Presets_Use");
        UseButton.Style = (Style)Application.Current.Resources[used ? "ToolsActiveButton" : "ToolsSecondaryButton"];
        // Nothing to go back to before the first change by hand
        UseButton.Visibility = entries.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(UseButton, Loc.Format(used ? "Widgets_Presets_InUseName" : "Widgets_Presets_UseName", Title.Text));
        var all = WidgetPresets.Of(_preset).Count;
        Contents.Text = Loc.KeepLastWords(
            _preset == WidgetPreset.All ? Loc.Get("Widgets_Presets_AllHas")
            : entries.Count == 0 ? Loc.Get("Widgets_Presets_NoneYet")
            : string.Join(WidgetFaces.Comma, entries.Select(e => Loc.Get("Widget_Label_" + e.Kind))));
        // A small or much enlarged screen: said, so nobody looks for the others
        var some = _preset != WidgetPreset.Mine && entries.Count < all;
        Room.Visibility = some ? Visibility.Visible : Visibility.Collapsed;
        if (some) Room.Text = Loc.KeepLastWords(Loc.Format("Widgets_Presets_Room", entries.Count, all));
        Draw(scene, entries, screen, dark);
    }

    private void Draw(WidgetScene scene, IReadOnlyList<WidgetEntry> entries, ScreenArea screen, bool dark)
    {
        var places = string.Join(";", entries.Select(e => $"{e.Kind},{e.Size},{e.Spot?.Screen},{e.Spot?.FromRight},{e.Spot?.FromBottom},{e.Spot?.X},{e.Spot?.Y}"));
        var drawn = (scene.Snapshot with { Refreshing = false }, scene.Imports, scene.PicturesCome, scene.Opacity, scene.Environment, screen, places, dark, string.Join(';', scene.Screens));
        if (drawn.Equals(_drawn)) return;
        _drawn = drawn;
        var now = DateTimeOffset.Now;
        using var picture = WidgetScreenPicture.Draw(WidgetCard.Wall(dark), entries, screen, scene.Screens, e => scene.Face(e.Kind, e.Size, now), new WidgetLook(dark, scene.Opacity, Pictures: scene.Pictures), PictureWidth);
        Picture.Source = WidgetCard.Bitmap(picture);
    }

    private void Use_Click(object sender, RoutedEventArgs e) => _widgets.Choose(_preset);
}
