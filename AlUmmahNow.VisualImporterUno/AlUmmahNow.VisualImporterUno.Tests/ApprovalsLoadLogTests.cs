using System.Net.Sockets;
using AlUmmahNow.Data.Models;
using AlUmmahNow.Data.Models.FileScanning;
using AlUmmahNow.Data.Services;
using AlUmmahNow.Data.Video;
using AlUmmahNow.VisualImporterUno.Services;
using AlUmmahNow.VisualImporterUno.ViewModels;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

/// <summary>Why the Approvals page stayed empty is in the app's log (#207), without what the messages can name.</summary>
[Collection("CultureSensitive")]
public sealed class ApprovalsLoadLogTests
{
    private const string Private = "Could not open /Users/mariam/Lessons/lesson-01.mp4 for mariam@example.com, channel ch_secret, Bearer abc.def";

    private sealed class Sink : ILogEventSink
    {
        public readonly List<LogEvent> Events = new();
        public void Emit(LogEvent e) => Events.Add(e);
        public string Text => string.Join("\n", Events.Select(e => $"{e.Level} {e.RenderMessage()} {e.Exception}"));
    }

    private readonly Sink _sink = new();
    private readonly Mock<FileScanSignalRClient> _scanner = new("http://127.0.0.1:59998");

    private ApprovalViewModel Page()
    {
        _scanner.Setup(s => s.IsConnected).Returns(true);
        _scanner.Setup(s => s.GetApprovalStatisticsAsync(It.IsAny<Guid?>())).ReturnsAsync(new ApprovalStatistics());
        return new(_scanner.Object, new Mock<IFilterPresetService>().Object, new Mock<INotificationService>().Object, new VideoThumbnailService(NullLogger<VideoThumbnailService>.Instance),
            start: false, new LoggerConfiguration().WriteTo.Sink(_sink).CreateLogger()) { EnableNotifications = false };
    }

    private void IsPrivate()
    {
        foreach (var part in new[] { "mariam", "lesson-01", "ch_secret", "abc.def", "Could not open" }) _sink.Text.Should().NotContain(part);
    }

    [Fact]
    public async Task AFailedLoad_IsLogged_WithItsCause_AndWithoutItsMessage()
    {
        var page = Page();
        _scanner.Setup(s => s.GetPendingApprovalsAsync()).ThrowsAsync(new HttpRequestException(Private, new SocketException((int)SocketError.ConnectionRefused)));
        await page.RefreshApprovalsCommand.ExecuteAsync(null);
        _sink.Events.Should().ContainSingle(e => e.Level == LogEventLevel.Error);
        _sink.Text.Should().Contain("Failed at \"load\"").And.Contain("System.Net.Http.HttpRequestException").And.Contain("System.Net.Sockets.SocketException").And.Contain("LoadApprovalsAsync");
        IsPrivate();
        // The page itself still says it in full
        page.StatusMessage.Should().Contain(Private);
    }

    [Fact]
    public async Task AFailureWhileTheListIsShown_IsLogged()
    {
        var page = Page();
        _scanner.Setup(s => s.GetPendingApprovalsAsync()).ReturnsAsync([new PendingApprovalDto { Id = Guid.NewGuid(), FileName = "lesson-01.mp4", ChannelName = "ch_secret" }]);
        page.PendingApprovals.CollectionChanged += (_, e) =>
        {
            if (e.NewItems is not null) throw new InvalidOperationException(Private);
        };
        await page.RefreshApprovalsCommand.ExecuteAsync(null);
        _sink.Text.Should().Contain("Failed at \"show after load\"").And.Contain("System.InvalidOperationException");
        IsPrivate();
    }

    [Fact]
    public async Task ALoad_SaysHowManyItListed_AndNoNames()
    {
        var page = Page();
        _scanner.Setup(s => s.GetPendingApprovalsAsync()).ReturnsAsync([new PendingApprovalDto { Id = Guid.NewGuid(), FileName = "lesson-01.mp4", ChannelName = "ch_secret" }]);
        await page.RefreshApprovalsCommand.ExecuteAsync(null);
        _sink.Events.Select(e => e.RenderMessage()).Should().Equal("[Approvals] Loading", "[Approvals] The scanner answered: 1 files", "[Approvals] Shown: 1 listed, 1 match the filters");
        IsPrivate();
    }
}
