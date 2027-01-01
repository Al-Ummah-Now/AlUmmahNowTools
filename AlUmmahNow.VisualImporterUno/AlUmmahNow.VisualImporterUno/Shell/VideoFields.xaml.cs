using AlUmmahNow.VisualImporterUno.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>
/// What is known of a video and what can be corrected before it goes up: its title, tags and caption languages. The same in Bulk
/// Import and in a channel folder's list.
/// </summary>
public sealed partial class VideoFields : UserControl
{
    public static readonly DependencyProperty RowProperty = DependencyProperty.Register(nameof(Row), typeof(ReviewRow), typeof(VideoFields), new PropertyMetadata(null));

    public static readonly DependencyProperty ShowTagsProperty = DependencyProperty.Register(nameof(ShowTags), typeof(bool), typeof(VideoFields), new PropertyMetadata(true));

    public VideoFields() => InitializeComponent();

    public ReviewRow? Row { get => (ReviewRow?)GetValue(RowProperty); set => SetValue(RowProperty, value); }

    /// <summary>Not for a video that is up already: its tags are changed on the site.</summary>
    public bool ShowTags { get => (bool)GetValue(ShowTagsProperty); set => SetValue(ShowTagsProperty, value); }

    /// <summary>The sender's Tag is the <see cref="ReviewRow"/>.</summary>
    public event RoutedEventHandler? TagsClick;

    private void Tags_Click(object sender, RoutedEventArgs e) => TagsClick?.Invoke(sender, e);
}
