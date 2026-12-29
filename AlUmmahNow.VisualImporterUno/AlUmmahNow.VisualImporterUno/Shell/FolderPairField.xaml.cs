using AlUmmahNow.VisualImporterUno.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>The content of the dialog that adds or changes a channel folder.</summary>
public sealed partial class FolderPairField : UserControl
{
    private readonly XamlRoot _root;

    public FolderPairForm Form { get; }

    internal ScrollViewer Scroller { get; }

    public FolderPairField(FolderPairForm form, XamlRoot root)
    {
        (Form, _root) = (form, root);
        InitializeComponent();
        if (form.Channel is { } channel) ChannelBox.Text = channel.LocalizedName;
        SuggestionsUnderBox.Attach(ChannelBox);
        SuggestionBoxes.Attach(ChannelBox, form.ChannelSearch, chosen => form.Channel = chosen);
        Scroller = DialogScroll.Of(this);
        Scroller.MaxHeight = 560;
        Fit();
        void Changed(XamlRoot sender, XamlRootChangedEventArgs args) => Fit();
        Loaded += (_, _) => _root.Changed += Changed;
        Unloaded += (_, _) => _root.Changed -= Changed;
    }

    /// <summary>A definite width, so the dialog does not jump with what is typed; never more than the window has.</summary>
    private void Fit() => Width = Math.Min(560, Math.Max(200, _root.Size.Width - 96));

    private void ChannelBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (Loc.IsArabic && Find(ChannelBox) is { } typed) BoxAlignment.Set(typed, TextAlignment.Start);
    }

    /// <summary>A path reads left to right and starts at the page's own side; the empty box's hint is in the page's language.</summary>
    private void FolderBox_TextChanged(object sender, RoutedEventArgs e)
    {
        if (!Loc.IsArabic) return;
        var empty = string.IsNullOrEmpty(FolderBox.Text);
        var direction = empty ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        if (FolderBox.FlowDirection != direction) FolderBox.FlowDirection = direction;
        BoxAlignment.Set(FolderBox, empty ? TextAlignment.Start : TextAlignment.Right);
    }

    private async void Browse_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder, ViewMode = PickerViewMode.List };
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.Current.MainWindow));
            if (await picker.PickSingleFolderAsync() is { } folder) Form.Folder = folder.Path;
        }
        catch (Exception ex)
        {
            Form.SaveError = Loc.GetWithDetail("Import_FolderFailed", ex.Message);
        }
    }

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
