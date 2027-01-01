using AlUmmahNow.ToolsCore;
using AlUmmahNow.VisualImporterUno.Shell;
using Microsoft.UI.Xaml;

namespace AlUmmahNow.VisualImporterUno
{
    /// <summary>
    /// The app's window: hosts the shell (header, sign-in, staff gate, workspace). The navigation
    /// calls the pages make go to the workspace when it is shown.
    /// </summary>
    public sealed partial class MainWindow : Window
    {
        private readonly ShellState _state;
        private ToolsShell? _shell;

        public MainWindow(ShellState state)
        {
            _state = state;
            InitializeComponent();
            UpdateTitle();
            BuildShell();
            Activated += (_, _) => _state.RefreshDeviceLanguage();
            _state.LanguageChanged += (_, _) => DispatcherQueue.TryEnqueue(() =>
            {
                BuildShell();
                UpdateTitle();
            });
            _state.Changed += (_, _) => DispatcherQueue.TryEnqueue(UpdateTitle);
            Closed += (_, _) => (_shell?.Workspace as IDisposable)?.Dispose();
            // Closing the window quits the app, asking first when imports are running (Tools #78)
            AppQuit.Attach(this, () => _state.Preferences.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight);
        }

        public ToolsShell? Shell => _shell;

        private WorkspaceView? Workspace => _shell?.Workspace as WorkspaceView;

        /// <summary>A new shell in the new language: every x:Uid string and the flow direction reload</summary>
        private void BuildShell()
        {
            (_shell?.Workspace as IDisposable)?.Dispose();
            _shell = new ToolsShell(_state, () => new WorkspaceView(Environment.GetEnvironmentVariable("TOOLS_DEMO_PAGE")));
            Host.Children.Clear();
            Host.Children.Add(_shell);
        }

        private void UpdateTitle()
        {
            var title = BrandText.With(ToolsShell.L("Shell_WindowTitle"), _state.ShownBrand);
            Title = _state.Session.Environment.Kind switch
            {
                ToolsEnvironmentKind.Qa => title + " (" + ToolsShell.L("Shell_BadgeQa") + ")",
                ToolsEnvironmentKind.Stage => title + " (" + ToolsShell.L("Shell_BadgeStage") + ")",
                _ => title,
            };
        }

        /// <summary>A page, and the part of it a link names.</summary>
        internal bool Open(AppLink link) => Workspace?.Open(link) == true;

        internal bool Has(string page) => Workspace?.Has(page) == true;

        public void NavigateToImportView() => Workspace?.NavigateToImportView();
        public void NavigateToQueueView() => Workspace?.NavigateToQueueView();
        public void NavigateToDashboardView() => Workspace?.NavigateToDashboardView();
        public void NavigateToWidgets() => Workspace?.NavigateToWidgets();
        public void NavigateToSettingsView() => Workspace?.NavigateToSettingsView();
        public void NavigateToChannelFoldersView() => Workspace?.NavigateToChannelFoldersView();
    }
}
