using AlUmmahNow.VisualImporterUno.Shell;
using AlUmmahNow.VisualImporterUno.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace AlUmmahNow.VisualImporterUno.Views;

/// <summary>The dialog with a file's tags: of a video found on the Import page, and of a file in the queue.</summary>
internal static class TagsDialog
{
    /// <summary>One file's tags in a dialog, which stays open until they are saved.</summary>
    public static async Task ShowAsync(FrameworkElement page, TagsEditor? editor)
    {
        if (editor is null) return;
        using var open = editor;
        var resources = Application.Current.Resources;
        var field = new TagField(editor.Field);
        var title = new RightToLeftText { Text = editor.Title, TextStyle = (Style)resources["ToolsBody"] };
        var loading = new ProgressRing { Width = 24, Height = 24, IsIndeterminate = BulkImportViewModel.SpinnersMove, Value = 100, HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetName(loading, Loc.Get("Tags_Loading"));
        var error = new LinesText { TextStyle = (Style)resources["ToolsMuted"], Foreground = (Microsoft.UI.Xaml.Media.Brush)resources["FanousErrorTextBrush"], InPopup = true };
        AutomationProperties.SetLiveSetting(error, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Assertive);
        var again = new HyperlinkButton { Content = Loc.PopupLine(Loc.Get("Tags_LoadAgain")), Style = (Style)resources["ToolsLinkButton"], Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(-8, 0, 0, 0) };
        again.Click += async (_, _) => await editor.LoadAsync();
        var panel = new StackPanel { Spacing = 12 };
        foreach (var part in new UIElement[] { title, loading, field, error, again }) panel.Children.Add(part);
        var scroller = DialogScroll.Of(panel);
        var root = page.XamlRoot;
        void Fit()
        {
            // A definite width, so that rows of chips wrap; never more than the window has
            panel.Width = Math.Min(560, Math.Max(200, root.Size.Width - 96));
            scroller.MaxHeight = Math.Clamp(root.Size.Height - 210, 100, 560);
        }
        void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => Fit();
        Fit();
        var dialog = new ContentDialog
        {
            Title = Loc.PopupLine(Loc.Get("Tags_Title")),
            PrimaryButtonText = Loc.PopupLine(Loc.Get("Tags_Save")),
            CloseButtonText = Loc.PopupLine(Loc.Get("Import_Cancel")),
            DefaultButton = ContentDialogButton.Primary,
            Content = scroller,
            FlowDirection = page.FlowDirection,
            XamlRoot = root,
        };
        dialog.Resources["ContentDialogMaxWidth"] = 660.0;
        if (Loc.IsArabic && ShellState.TextFontFor("ar") is { } font) dialog.FontFamily = font;
        DialogLook.Apply(dialog);
        // Not before the dialog is open: it would put the keyboard on the first chip, whose tooltip then opens by itself
        var isOpen = false;
        void Show()
        {
            loading.Visibility = editor is { IsBusy: true, IsReady: false } ? Visibility.Visible : Visibility.Collapsed;
            field.Visibility = isOpen && editor.IsReady ? Visibility.Visible : Visibility.Collapsed;
            error.Text = editor.Error;
            error.Visibility = editor.Error.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            again.Visibility = editor.CanLoadAgain ? Visibility.Visible : Visibility.Collapsed;
            dialog.IsPrimaryButtonEnabled = editor is { IsReady: true, IsBusy: false };
        }
        editor.PropertyChanged += (_, _) => Show();
        Show();
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            try
            {
                args.Cancel = !await editor.SaveAsync();
                // Its reason is at the box or under the field, which may be scrolled away
                if (args.Cancel && editor.Error.Length > 0) error.StartBringIntoView();
                else if (args.Cancel) field.FocusBox();
            }
            finally
            {
                deferral.Complete();
            }
        };
        dialog.Opened += async (_, _) =>
        {
            isOpen = true;
            Show();
            await editor.LoadAsync();
            if (!editor.IsReady) return;
            if (!ImportWorkspace.Current.IsDemo) field.FocusBox();
            else if (Environment.GetEnvironmentVariable("TOOLS_DEMO_IMPORT_DIALOG") == "tags-long") field.Enter(DemoImport.PastedTags);
            // A tag of the other language, beside the last one
            else if (Environment.GetEnvironmentVariable("TOOLS_DEMO_IMPORT_DIALOG") == "tags-typing") field.Enter(Loc.IsArabic ? "Fa" : "ال");
            else if (Environment.GetEnvironmentVariable("TOOLS_DEMO_IMPORT_DIALOG") == "tags-tip")
            {
                await System.Threading.Tasks.Task.Delay(800);
                field.ShowTip();
            }
        };
        root.Changed += RootChanged;
        try
        {
            await AppDialogs.ShowAsync(_ => dialog, AlUmmahNow.ToolsCore.DialogKind.Question, root);
        }
        finally
        {
            root.Changed -= RootChanged;
        }
    }
}
