using AlUmmahNow.VisualImporterUno.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>What stands behind the pages, as each page asks for it when it opens.</summary>
internal static class PageModels
{
    public static void Add(IServiceCollection services)
    {
        // Pages on which something is chosen or typed: the same again until the person signs out
        Keep<BulkImportViewModel>(services);
        Keep<QueueViewModel>(services);
        Keep<SocialSourcesViewModel>(services);
        Keep<ChannelFoldersViewModel>(services);
        Keep<FFmpegSettingsViewModel>(services);
        // Only shows, or applies at once: read anew at each visit
        services.AddTransient<DashboardViewModel>();
        services.AddTransient<SettingsViewModel>();
    }

    private static void Keep<T>(IServiceCollection services) where T : class, IKeptPage =>
        services.AddTransient(app => ImportWorkspace.Current.Pages.Get(() => ActivatorUtilities.CreateInstance<T>(app)));
}
