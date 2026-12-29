using AlUmmahNow.VisualImporterUno.Converters;
using AlUmmahNow.VisualImporterUno.Services;
using AlUmmahNow.VisualImporterUno.ViewModels;
using FluentAssertions;
using Moq;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

public sealed class SettingsViewModelTests
{
    [Fact]
    public void The_notification_switches_are_the_services_and_are_changed_at_once()
    {
        var notifications = new Mock<INotificationService>();
        notifications.SetupProperty(n => n.IsEnabled, false);
        notifications.SetupProperty(n => n.IsSoundEnabled, true);
        var page = new SettingsViewModel(notifications.Object);
        (page.EnableNotifications, page.EnableNotificationSound).Should().Be((false, true));
        var changed = new List<string?>();
        page.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        page.EnableNotifications = true;
        page.EnableNotificationSound = false;
        page.EnableNotificationSound = false;
        (notifications.Object.IsEnabled, notifications.Object.IsSoundEnabled).Should().Be((true, false));
        changed.Should().Equal(nameof(page.EnableNotifications), nameof(page.EnableNotificationSound));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData("not-a-bool", false)]
    public void BoolNegationConverter_NegatesBooleansAndDefaultsNonBooleansToFalse(object input, bool expected)
    {
        var converter = new BoolNegationConverter();
        converter.Convert(input, typeof(bool), string.Empty, "en-US").Should().Be(expected);
        converter.ConvertBack(input, typeof(bool), string.Empty, "en-US").Should().Be(expected);
    }
}
