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
    private WidgetSize _size = WidgetSize.Medium;
    private bool _showing;
    private (WidgetScene Scene, WidgetSize Size, bool Dark, double Scale)? _drawn;

    public WidgetCard(WidgetService widgets, WidgetKind kind)
    {
        (_widgets, _kind) = (widgets, kind);
        InitializeComponent();
        Title.Text = Loc.Get("Widget_Label_" + kind);
        About.Text = Loc.KeepLastWords(Loc.Get("Widgets_About_" + kind));
        SizeLabel.Text = Loc.Get("Widgets_SizeLabel");
        OnText.Text = Loc.Get("Widgets_On");
        AddButton.Content = Loc.Get("Widgets_Add");
        RemoveButton.Content = Loc.Get("Widgets_Remove");
        AutomationProperties.SetName(AddButton, Loc.Format("Widgets_AddName", Title.Text));
        AutomationProperties.SetName(RemoveButton, Loc.Format("Widgets_RemoveName", Title.Text));
        foreach (var size in WidgetBoard.SizesOf(kind))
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
        SizeChanged += (_, e) =>
        {
            // The picture, and enough beside it for the three sizes on one line
            var beside = e.NewSize.Width >= 780;
            Grid.SetRow(Words, beside ? 0 : 1);
            Grid.SetColumn(Words, beside ? 1 : 0);
            Grid.SetColumnSpan(Words, beside ? 1 : 2);
        };
    }

    internal void Show(WidgetScene scene, bool dark)
    {
        var piece = scene.Pieces.FirstOrDefault(p => p.Kind == _kind);
        if (piece is not null) _size = piece.Size;
        _showing = true;
        _sizes[_size].IsChecked = true;
        _showing = false;
        AddButton.Visibility = piece is null ? Visibility.Visible : Visibility.Collapsed;
        RemoveButton.Visibility = OnNote.Visibility = piece is null ? Visibility.Collapsed : Visibility.Visible;
        Draw(scene, dark);
    }

    private void Draw(WidgetScene scene, bool dark)
    {
        var scale = XamlRoot?.RasterizationScale ?? 1;
        // Many things change the board; only some of them change this picture
        if (_drawn is { } last && last.Scene.Snapshot == scene.Snapshot && last.Scene.Opacity == scene.Opacity && last.Scene.Environment == scene.Environment && last.Size == _size && last.Dark == dark && last.Scale == scale) return;
        _drawn = (scene, _size, dark, scale);
        var (width, height) = ((int)Math.Round(416 * scale), (int)Math.Round(212 * scale));
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        var wall = dark ? _night ??= WidgetWallpaper.Draw(1280, 720, dark: true) : _day ??= WidgetWallpaper.Draw(1280, 720, dark: false);
        var smooth = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);
        // The dunes and the sky over them: the part of the picture a preview is cut from
        surface.Canvas.DrawImage(wall, SKRect.Create(300, 250, 920, 920f * height / width), info.Rect, smooth);
        var face = WidgetFaces.Of(_kind, _size, scene.Snapshot, scene.Environment, DateTimeOffset.Now);
        var (w, h) = WidgetPainter.PictureOf(_size);
        // Small and medium at the same scale, so they can be compared; a large one has to be drawn smaller to fit
        var fit = (float)(scale * (_size == WidgetSize.Large ? 212.0 / h : 0.84));
        using var widget = WidgetPainter.Render(face, new WidgetLook(dark, scene.Opacity), fit);
        surface.Canvas.DrawImage(widget, (width - w * fit) / 2, (height - h * fit) / 2);
        using var picture = surface.Snapshot();
        var pixels = new byte[info.BytesSize];
        System.Runtime.InteropServices.Marshal.Copy(picture.PeekPixels()?.GetPixels() ?? throw new InvalidOperationException("The preview has no pixels"), pixels, 0, pixels.Length);
        var bitmap = new WriteableBitmap(width, height);
        pixels.CopyTo(bitmap.PixelBuffer);
        bitmap.Invalidate();
        Preview.Source = bitmap;
        AutomationProperties.SetName(Preview, face.Spoken);
    }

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
