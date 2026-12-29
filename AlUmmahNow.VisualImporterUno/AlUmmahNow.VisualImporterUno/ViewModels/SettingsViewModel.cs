using AlUmmahNow.VisualImporterUno.Services;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AlUmmahNow.VisualImporterUno.ViewModels;

/// <summary>The Settings page's notification switches, saved as they are changed.</summary>
public sealed class SettingsViewModel(INotificationService notifications) : ObservableObject
{
    public bool EnableNotifications
    {
        get => notifications.IsEnabled;
        set
        {
            if (notifications.IsEnabled == value) return;
            notifications.IsEnabled = value;
            OnPropertyChanged();
        }
    }

    public bool EnableNotificationSound
    {
        get => notifications.IsSoundEnabled;
        set
        {
            if (notifications.IsSoundEnabled == value) return;
            notifications.IsSoundEnabled = value;
            OnPropertyChanged();
        }
    }
}
