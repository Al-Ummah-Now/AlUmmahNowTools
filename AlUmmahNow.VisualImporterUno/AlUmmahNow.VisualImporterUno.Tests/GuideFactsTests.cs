using AlUmmahNow.ToolsCore;
using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.ToolsCore.Import.Folders;
using AlUmmahNow.ToolsCore.Transcription;
using AlUmmahNow.ToolsCore.Widgets;
using AlUmmahNow.VisualImporterUno.Guide;
using FluentAssertions;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

/// <summary>Numbers and defaults the guide tells are the app's own: whoever changes one is sent to the text.</summary>
public sealed class GuideFactsTests
{
    private static readonly GuideBook Book = GuideBook.Current;

    [Fact]
    public void Times_of_a_folder()
    {
        Tells("folder-checks", "kind-regular", $"every {FolderPairs.RegularEvery.TotalMinutes} minutes", $"every {FolderPairs.NetworkEvery.TotalMinutes} minutes");
        Tells("folder-problems", "waiting", $"for {FolderPairs.StandsStill.TotalMinutes} minute ");
        Tells("folder-problems", "folder-missing", $"every {FolderPairs.LookForFolderEvery.TotalSeconds} seconds");
    }

    [Fact]
    public void Numbers_of_the_queue()
    {
        var settings = new QueueSettings();
        Item("encoding", "at-once").Default!.English.Should().Be(settings.ParallelFor(ImportStepKind.Encode).ToString());
        Item("at-once", "checks").Default!.English.Should().Be(settings.ParallelFor(ImportStepKind.Hash).ToString());
        Item("at-once", "uploads").Default!.English.Should().Be(settings.ParallelFor(ImportStepKind.Upload).ToString());
        Item("at-once", "extras").Default!.English.Should().Be(settings.ParallelFor(ImportStepKind.Attach).ToString());
        Tells("encoding", "at-once", $"from 1 to {QueueSettings.MaxEncodes}.");
        Tells("at-once", "uploads", $"from 1 to {QueueSettings.MaxUploads}.");
        Book.Find("problems-site")!.What.English.Should().Contain($"up to {settings.MaxAttempts} times");
    }

    [Fact]
    public void What_is_chosen_at_first()
    {
        var first = new ToolsPreferences();
        On("encoding", "here").Should().Be(first.EncodeHere);
        On("encoding", "hardware").Should().Be(first.HardwareEncoding);
        On("diagnostics", "auto").Should().Be(first.SendDiagnosticLogs);
        Item("speech", "model").Default!.Key.Should().Be("ImportModel_" + CoreTranscriber.DefaultModel);
        CoreTranscriber.Offered.Should().OnlyContain(m => Book.Find("speech")!.Items.Any(i => i.Name!.Key == "ImportModel_" + m));

        var board = new WidgetBoard();
        On("widgets-look", "lock").Should().Be(board.Locked);
        On("widgets-look", "click-through").Should().Be(board.ClickThrough);
        On("widgets-look", "on-top").Should().Be(board.OnTop);
        Item("widgets-look", "opacity").Default!.English.Should().Be(WidgetBoard.DefaultOpacity + "%");
        Tells("widgets-look", "period", string.Join(", ", WidgetAsk.Periods.Take(2)) + " or " + WidgetAsk.Periods[^1]);
        Book.Find("widgets-look")!.Items.Single(i => i.Covers.Contains("WidgetPace." + WidgetBoard.DefaultPace)).Default.Should().NotBeNull();
    }

    private static GuideItem Item(string topic, string item) => Book.Find(topic)!.Items.Single(i => i.Id == item);

    private static bool On(string topic, string item) => Item(topic, item).Default!.English == "On";

    private static void Tells(string topic, string item, params string[] facts)
    {
        foreach (var fact in facts) (Item(topic, item).Text!.English + " " + Item(topic, item).Do?.English).Should().Contain(fact);
    }
}
