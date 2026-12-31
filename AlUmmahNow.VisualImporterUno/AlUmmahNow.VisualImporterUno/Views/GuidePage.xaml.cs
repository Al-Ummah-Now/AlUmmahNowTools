using Microsoft.UI.Xaml.Controls;

namespace AlUmmahNow.VisualImporterUno.Views;

/// <summary>How everything in the app works, offline (Guide/GuideView).</summary>
public sealed partial class GuidePage : Page
{
    public GuidePage() => InitializeComponent();

    /// <summary>The part of an <see cref="Shell.AppLink"/> to the guide.</summary>
    public void Open(string part) => GuideOfApp.Open(part);
}
