using System.Reflection;
using AlUmmahNow.Data.Models;
using AlUmmahNow.Data.Models.FileScanning;
using AlUmmahNow.Data.Services;
using AlUmmahNow.Data.Video;
using AlUmmahNow.VisualImporterUno.Services;
using AlUmmahNow.VisualImporterUno.Shell;
using AlUmmahNow.VisualImporterUno.ViewModels;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Serilog;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

/// <summary>
/// The Approvals page has its list once the scanner has one, whatever happens while it loads, and otherwise says why it is empty
/// (#207). Each test decides when the scanner answers; nothing waits for a time.
/// </summary>
[Collection("CultureSensitive")]
public sealed class ApprovalsFirstLoadTests
{
    private sealed class Scanner
    {
        public readonly Mock<FileScanSignalRClient> Client = new("http://127.0.0.1:59998");
        public readonly Mock<IFilterPresetService> Presets = new();
        public readonly List<TaskCompletionSource<List<PendingApprovalDto>>> Asked = new();
        public bool Connected = true;
        private TaskCompletionSource? _next;

        /// <summary>Done when it is asked for the list once more.</summary>
        public Task NextAsked()
        {
            lock (Asked) return (_next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }

        public Scanner()
        {
            Client.Setup(s => s.IsConnected).Returns(() => Connected);
            Client.Setup(s => s.GetApprovalStatisticsAsync(It.IsAny<Guid?>())).ReturnsAsync(new ApprovalStatistics { TotalPending = 2 });
            Client.Setup(s => s.GetPendingApprovalsAsync()).Returns(() =>
            {
                var answer = new TaskCompletionSource<List<PendingApprovalDto>>(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (Asked)
                {
                    Asked.Add(answer);
                    _next?.TrySetResult();
                }
                return answer.Task;
            });
            Presets.Setup(p => p.GetAllPresetsAsync()).ReturnsAsync(new List<FilterPreset>());
        }

        public ApprovalViewModel Page() => new(Client.Object, Presets.Object, new Mock<INotificationService>().Object, new VideoThumbnailService(NullLogger<VideoThumbnailService>.Instance),
            start: false, new LoggerConfiguration().CreateLogger()) { EnableNotifications = false };

        public void Report(ServiceStatus status)
        {
            Connected = status == ServiceStatus.Connected;
            typeof(FileScanSignalRClient).GetMethod("RaiseServiceStatus", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Client.Object, [status]);
        }
    }

    private static List<PendingApprovalDto> Files() =>
    [
        new() { Id = Guid.NewGuid(), FileName = "seerah-episode-24.mp4", ChannelName = "Seerah Series", Extension = ".mp4", DetectedAt = new DateTime(2026, 12, 2) },
        new() { Id = Guid.NewGuid(), FileName = "khutbah-gratitude.mp4", ChannelName = "Friday Khutbah", Extension = ".mp4", DetectedAt = new DateTime(2026, 12, 1) },
    ];

    [Fact]
    public async Task TheScannerConnects_WhileTheStartIsStillAtIt_TheListIsLoaded()
    {
        var scanner = new Scanner { Connected = false };
        var presets = new TaskCompletionSource<List<FilterPreset>>(TaskCreationOptions.RunContinuationsAsynchronously);
        scanner.Presets.Setup(p => p.GetAllPresetsAsync()).Returns(presets.Task);
        var page = scanner.Page();
        var start = page.InitializeAsync();
        scanner.Report(ServiceStatus.Connected);
        presets.SetResult([]);
        await start;
        scanner.Asked.Should().ContainSingle();
        page.IsLoading.Should().BeTrue("the start is over, the load it did not begin is not");
        var loaded = page.RetryLoadCommand.ExecuteAsync(null); // joins the load under way
        scanner.Asked[0].SetResult(Files());
        await loaded;
        scanner.Asked.Should().ContainSingle();
        page.FilteredApprovals.Should().HaveCount(2);
        page.IsLoading.Should().BeFalse();
    }

    [Fact]
    public async Task AskedForAgainAndAgainDuringALoad_TheListIsLoadedOnceAfterIt()
    {
        var scanner = new Scanner();
        var page = scanner.Page();
        var start = page.InitializeAsync();
        for (var i = 0; i < 3; i++)
        {
            scanner.Report(ServiceStatus.Reconnecting);
            scanner.Report(ServiceStatus.Connected);
        }
        scanner.Asked.Should().ContainSingle("the load under way is not joined by others");
        var second = scanner.NextAsked();
        scanner.Asked[0].SetException(new InvalidOperationException("The connection was closed."));
        await second;
        page.IsLoading.Should().BeTrue();
        scanner.Asked[1].SetResult(Files());
        await start;
        scanner.Asked.Should().HaveCount(2);
        page.FilteredApprovals.Should().HaveCount(2);
        page.HasLoadProblem.Should().BeFalse();
        page.IsLoading.Should().BeFalse();
    }

    [Fact]
    public async Task TheScannerIsTurnedOn_WhileAnotherPageIsOpen_TheListIsLoaded()
    {
        var scanner = new Scanner { Connected = false };
        var page = scanner.Page();
        await page.InitializeAsync();
        page.ActivityLog.Should().BeEmpty("nothing is up to date yet");
        scanner.Report(ServiceStatus.Connected);
        scanner.Asked.Should().ContainSingle("the page that is opened next finds the scanner on, and hears of no change");
        var loaded = page.RetryLoadCommand.ExecuteAsync(null); // joins the load under way
        scanner.Asked[0].SetResult(Files());
        await loaded;
        scanner.Asked.Should().ContainSingle();
        page.FilteredApprovals.Should().HaveCount(2);
    }

    [Fact]
    public async Task TheFirstLoadFails_ThePageSaysWhy_AndTryAgainLoadsIt()
    {
        var scanner = new Scanner();
        var page = scanner.Page();
        page.PendingText.Should().Be("–", "0 would say that nothing waits");
        var start = page.InitializeAsync();
        scanner.Asked[0].SetException(new InvalidOperationException("The connection was closed."));
        await start;
        page.HasLoadProblem.Should().BeTrue();
        page.LoadProblemText.Should().Be("The connection was closed.");
        page.StatusMessage.Should().Contain("The connection was closed.");
        page.ListStatusText.Should().BeEmpty("the reason is said once");
        page.ActivityLog.Select(l => l.Message).Should().NotContain(Loc.Get("Approve_Started"));
        page.PendingText.Should().Be("–");
        page.NothingWaits.Should().BeFalse();
        // Typing does not take the reason away
        page.ExtensionFilter = "mp4";
        page.StatusMessage.Should().Contain("The connection was closed.");

        var again = page.RetryLoadCommand.ExecuteAsync(null);
        page.HasLoadProblem.Should().BeTrue("the button stays under the keyboard until the list is there");
        page.LoadProblemText.Should().Be(Loc.Get("Approve_Loading"));
        _ = page.RetryLoadCommand.ExecuteAsync(null);
        scanner.Asked.Should().HaveCount(2, "pressing it twice asks once");
        scanner.Asked[1].SetResult(Files());
        await again;
        page.HasLoadProblem.Should().BeFalse();
        page.PendingText.Should().Be("2");
        page.FilteredApprovals.Should().HaveCount(2);
    }

    [Fact]
    public async Task TheScannerNeverAnswers_ThePageSaysSo_AndTryAgainAsksAnew()
    {
        var scanner = new Scanner();
        var page = scanner.Page();
        var giveUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        page.GiveUp = () => giveUp.Task;
        var start = page.InitializeAsync();
        page.IsLoading.Should().BeTrue();
        giveUp.SetResult();
        await start;
        page.LoadProblemText.Should().Be(Loc.Get("Approve_NoAnswer"));
        page.IsLoading.Should().BeFalse();

        page.GiveUp = () => new TaskCompletionSource().Task;
        var again = page.RetryLoadCommand.ExecuteAsync(null);
        scanner.Asked[1].SetResult(Files());
        await again;
        scanner.Asked[0].SetResult([]);
        page.FilteredApprovals.Should().HaveCount(2, "the answer that came too late is dropped");
    }

    [Fact]
    public async Task TheListCannotBeShown_ThePageSaysWhy()
    {
        var scanner = new Scanner();
        var page = scanner.Page();
        page.PendingApprovals.CollectionChanged += (_, e) =>
        {
            if (e.NewItems is not null) throw new InvalidOperationException("Not in this window.");
        };
        var start = page.InitializeAsync();
        scanner.Asked[0].SetResult(Files());
        await start;
        page.LoadProblemText.Should().Be("Not in this window.");
        page.NothingWaits.Should().BeFalse();
    }

    [Fact]
    public async Task NothingIsWaiting_IsSaidOnlyOnceTheScannerHasSaidIt()
    {
        var scanner = new Scanner();
        var page = scanner.Page();
        page.NothingWaits.Should().BeFalse();
        var start = page.InitializeAsync();
        page.NothingWaits.Should().BeFalse();
        scanner.Asked[0].SetResult([]);
        await start;
        page.NothingWaits.Should().BeTrue();
        page.ListStatusText.Should().BeEmpty("there is nothing to choose");
        page.NoneMatch.Should().BeFalse();
    }

    [Fact]
    public async Task TypingWhileItLoads_LosesNothingOfTheList()
    {
        var scanner = new Scanner();
        var page = scanner.Page();
        var start = page.InitializeAsync();
        foreach (var typed in new[] { "f", "fr", "Friday Khutbah" }) page.ChannelFilter = typed;
        page.SortBy = "FileName";
        scanner.Asked[0].SetResult(Files());
        await start;
        page.PendingApprovals.Should().HaveCount(2);
        page.AvailableChannels.Should().Contain("Friday Khutbah");
        page.FilteredApprovals.Should().ContainSingle(a => a.ChannelName == "Friday Khutbah");
        page.ChannelFilter = null;
        page.FilteredApprovals.Should().HaveCount(2);
    }

    /// <summary>Before the list is there, the box finds no channel for what is typed, and Enter filters by just that.</summary>
    [Fact]
    public async Task PartOfANameEnteredWhileItLoads_ThePageSaysThatTheFiltersMatchNothing()
    {
        var scanner = new Scanner();
        var page = scanner.Page();
        var start = page.InitializeAsync();
        page.ChannelFilter = "fri";
        scanner.Asked[0].SetResult(Files());
        await start;
        page.FilteredApprovals.Should().BeEmpty();
        page.NothingWaits.Should().BeFalse();
        page.NoneMatch.Should().BeTrue();
        page.NoneMatchText.Should().Be(Loc.Plural("Approve_NoneMatch", 2));
        page.ClearFiltersCommand.Execute(null);
        page.NoneMatch.Should().BeFalse();
        page.FilteredApprovals.Should().HaveCount(2);
    }

    [Theory]
    [InlineData("mp4")]
    [InlineData(".mp4")]
    [InlineData("MKV, mp4")]
    public async Task TheFileTypesAreFound_AsTheBoxAsksForThem(string typed)
    {
        var scanner = new Scanner();
        var page = scanner.Page();
        var start = page.InitializeAsync();
        page.ExtensionFilter = typed;
        scanner.Asked[0].SetResult(Files());
        await start;
        page.FilteredApprovals.Should().HaveCount(2);
    }
}
