using System.Runtime.InteropServices.WindowsRuntime;
using AlUmmahNow.ToolsCore.Widgets;
using AlUmmahNow.VisualImporterUno.Shell;
using AlUmmahNow.VisualImporterUno.Widgets;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using SkiaSharp;

namespace AlUmmahNow.VisualImporterUno.Views;

/// <summary>One widget on the Widgets page: how it looks now, over a desktop picture, its size, and whether it is on the desktop.</summary>
internal sealed partial class WidgetCard : UserControl
{
    private static SKImage? _night, _day;
    private readonly WidgetService _widgets;
    private readonly WidgetKind _kind;
    private readonly Dictionary<WidgetSize, RadioButton> _sizes = [];
    private readonly Dictionary<int, RadioButton> _periods = [];
    private WidgetSize _size = WidgetSize.Medium;
    private bool _showing;
    private object? _drawn;

    public WidgetCard(WidgetService widgets, WidgetKind kind)
    {
        (_widgets, _kind) = (widgets, kind);
        InitializeComponent();
        Title.Text = Loc.Get("Widget_Label_" + kind);
        About.Text = Loc.KeepLastWords(Loc.Get("Widgets_About_" + kind));
        SizeLabel.Text = Loc.Get("Widgets_SizeLabel");
        AddButton.Content = Loc.Get("Widgets_Add");
        RemoveButton.Content = Loc.Get("Widgets_Remove");
        AutomationProperties.SetName(AddButton, Loc.Format("Widgets_AddName", Title.Text));
        AutomationProperties.SetName(RemoveButton, Loc.Format("Widgets_RemoveName", Title.Text));
        foreach (var size in Enum.GetValues<WidgetSize>())
        {
            var choice = new RadioButton { Content = Loc.Get("WidgetMenu_Size_" + size), GroupName = "size-" + kind, MinWidth = 0, Margin = new Thickness(0, 0, 14, 0) };
            choice.Checked += (_, _) =>
            {
                if (_showing) return;
                _size = size;
                // Before it is on the desktop the choice is kept here, and goes with it
                if (_widgets.Read(b => b.Find(_kind) is not null)) _widgets.Resize(_kind, size);
                else Draw(_widgets.Scene, ActualTheme == ElementTheme.Dark);
            };
            _sizes[size] = choice;
            Sizes.Children.Add(choice);
        }
        PeriodLabel.Visibility = Periods.Visibility = WidgetAsk.HasPeriod(kind) ? Visibility.Visible : Visibility.Collapsed;
        PeriodLabel.Text = Loc.Get("Widgets_PeriodLabel");
        if (WidgetAsk.HasPeriod(kind))
            foreach (var days in WidgetAsk.Periods)
            {
                var choice = new RadioButton { Content = Loc.Get("Widget_Stat_" + days), GroupName = "period-" + kind, MinWidth = 0, Margin = new Thickness(0, 0, 14, 0) };
                AutomationProperties.SetName(choice, Loc.Get("Widget_Last_" + days));
                choice.Checked += (_, _) => { if (!_showing) _widgets.SetDays(_kind, days); };
                _periods[days] = choice;
                Periods.Children.Add(choice);
            }
        PreviewFrame.SizeChanged += (_, _) => Draw(_widgets.Scene, ActualTheme == ElementTheme.Dark);
    }

    internal void Show(WidgetScene scene, bool dark)
    {
        var piece = scene.Pieces.FirstOrDefault(p => p.Kind == _kind);
        if (piece is not null) _size = piece.Size;
        _showing = true;
        _sizes[_size].IsChecked = true;
        if (_periods.TryGetValue(_widgets.DaysOf(_kind), out var period)) period.IsChecked = true;
        _showing = false;
        AddButton.Visibility = piece is null ? Visibility.Visible : Visibility.Collapsed;
        RemoveButton.Visibility = OnNote.Visibility = piece is null ? Visibility.Collapsed : Visibility.Visible;
        var waits = scene.Waiting.Contains(_kind);
        OnText.Text = Loc.Get(waits ? "Widgets_Waits" : "Widgets_On");
        OnMark.Visibility = waits ? Visibility.Collapsed : Visibility.Visible;
        Draw(scene, dark);
    }

    private void Draw(WidgetScene scene, bool dark)
    {
        if (PreviewFrame.ActualWidth < 1) return;
        var scale = XamlRoot?.RasterizationScale ?? 1;
        var (width, height) = ((int)Math.Round(PreviewFrame.ActualWidth * scale), (int)Math.Round(PreviewFrame.ActualHeight * scale));
        // Many things change the board; only some of them change this picture
        var drawn = (scene.Snapshot with { Refreshing = false }, scene.Imports, scene.PicturesCome, scene.Opacity, scene.Environment, _size, dark, width, height);
        if (drawn.Equals(_drawn)) return;
        _drawn = drawn;
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        var wall = Wall(dark);
        var smooth = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);
        // The dunes and the sky over them: the part of the picture a preview is cut from
        surface.Canvas.DrawImage(wall, SKRect.Create(300, 200, 920, 920f * height / width), info.Rect, smooth);
        var face = scene.Face(_kind, _size, DateTimeOffset.Now);
        var (w, h) = WidgetPainter.PictureOf(_size);
        // Small and medium at the same scale, so they can be compared; a large one has to be drawn smaller to fit
        var fit = (float)Math.Min(_size == WidgetSize.Large ? (double)height / h : scale * 0.88, (double)width / WidgetPainter.PictureOf(WidgetSize.Medium).Width);
        using var widget = WidgetPainter.Render(face, new WidgetLook(dark, scene.Opacity, Pictures: scene.Pictures), fit);
        surface.Canvas.DrawImage(widget, (width - w * fit) / 2, (height - h * fit) / 2);
        using var picture = surface.Snapshot();
        Preview.Source = Bitmap(picture);
        AutomationProperties.SetName(Preview, face.Spoken);
    }

    internal static WriteableBitmap Bitmap(SKImage picture)
    {
        var pixels = new byte[picture.Info.BytesSize];
        System.Runtime.InteropServices.Marshal.Copy(picture.PeekPixels()?.GetPixels() ?? throw new InvalidOperationException("The picture has no pixels"), pixels, 0, pixels.Length);
        var bitmap = new WriteableBitmap(picture.Width, picture.Height);
        pixels.CopyTo(bitmap.PixelBuffer);
        bitmap.Invalidate();
        return bitmap;
    }

    /// <summary>The desktop picture the previews stand on.</summary>
    internal static SKImage Wall(bool dark) => dark ? _night ??= WidgetWallpaper.Draw(1280, 720, dark: true) : _day ??= WidgetWallpaper.Draw(1280, 720, dark: false);

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        _widgets.Add(_kind, _size);
        AppDialogs.KeepFocus(RemoveButton);
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        _widgets.Remove(_kind);
        AppDialogs.KeepFocus(AddButton);
    }
}
