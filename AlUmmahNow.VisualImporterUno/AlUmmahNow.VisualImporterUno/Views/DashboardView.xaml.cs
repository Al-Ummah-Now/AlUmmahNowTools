using AlUmmahNow.VisualImporterUno.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AlUmmahNow.VisualImporterUno.Views
{
    /// <summary>The workspace home: how the channel folders stand, the import page, and problems to act on.</summary>
    public sealed partial class DashboardView : Page
    {
        public DashboardViewModel ViewModel { get; }

        public DashboardView()
        {
            ViewModel = App.GetService<DashboardViewModel>();
            InitializeComponent();
            Loaded += (_, _) => ViewModel.Attach();
            Unloaded += (_, _) => ViewModel.Detach();
        }

        private static MainWindow? Window => App.Current.MainWindow as MainWindow;

        private void Folders_Click(object sender, RoutedEventArgs e) => Window?.NavigateToChannelFoldersView();

        private void StartNewImportButton_Click(object sender, RoutedEventArgs e) => Window?.NavigateToImportView();

        private void Problem_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is DashboardProblem { PairId: null })
            {
                ImportView.OpenOn = ("", QueueGroup.NeedsYou);
                Window?.NavigateToImportView();
            }
            else Window?.NavigateToChannelFoldersView();
        }
    }
}
