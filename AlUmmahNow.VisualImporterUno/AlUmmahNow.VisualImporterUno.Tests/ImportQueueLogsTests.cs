using System.IO;
using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.VisualImporterUno.ViewModels;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

public sealed class ImportQueueLogsTests
{
    [Fact]
    public async Task Only_the_current_attempt_is_inline_and_support_actions_use_the_full_history()
    {
        var folder = Path.Combine(Path.GetTempPath(), "tools-log-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var queue = new ImportQueue(Path.Combine(folder, "queue.json"), []);
            var first = AddFile(queue, folder, "one.mp4");
            var second = AddFile(queue, folder, "two.mp4");
            var firstRow = new QueueRow(first.Id, first.Video.FileName, "One");
            var secondRow = new QueueRow(second.Id, second.Video.FileName, "Two");
            var api = new DiagnosticApi();
            var logs = new ImportQueueLogs(queue, api, [firstRow, secondRow]);
            AddLine(first, "started", "First start", "Upload");
            AddLine(first, "example", "Old event");
            AddLine(first, "attempt", "Automatic retry", "Upload", "2");
            AddLine(first, "example", "Current event");

            logs.Toggle(firstRow);
            Assert.True(firstRow.ShowLog);
            Assert.True(firstRow.HasEarlierAttempts);
            Assert.Equal(1, firstRow.EarlierAttempts);
            Assert.Equal(2, firstRow.LogEntries.Count);
            Assert.Equal("Current event", firstRow.LogEntries[^1].Text);
            Assert.DoesNotContain(firstRow.LogEntries, entry => entry.Text.Contains("Old event"));

            var history = logs.History(firstRow);
            Assert.Equal(first.Log.Count, history.Count);
            Assert.Contains(history, entry => entry.Text == "Old event");
            Assert.Contains(history, entry => entry.Text == "Current event");
            var copied = logs.CopyText(firstRow);
            Assert.Contains("Old event", copied);
            Assert.Contains("Current event", copied);
            Assert.Equal("ERR-AAAA-BBBB", await logs.SendDiagnosticAsync(firstRow));
            Assert.NotNull(api.Sent);
            Assert.Equal(first.Log.Count, api.Sent.EntryCount);
            Assert.Contains("Old event", api.Sent.Content);
            Assert.Contains("Current event", api.Sent.Content);

            AddLine(first, "resumed", "Resumed");
            AddLine(first, "example", "After resume");
            logs.Refresh(firstRow);
            Assert.Equal(2, firstRow.EarlierAttempts);
            Assert.Equal(2, firstRow.LogEntries.Count);
            Assert.Equal("After resume", firstRow.LogEntries[^1].Text);

            logs.Toggle(secondRow);
            Assert.False(firstRow.ShowLog);
            Assert.True(secondRow.ShowLog);
            Assert.False(secondRow.HasEarlierAttempts);
            Assert.Single(secondRow.LogEntries);
            logs.Toggle(secondRow);
            Assert.False(secondRow.ShowLog);
            logs.Toggle(firstRow);
            Assert.True(firstRow.ShowLog);
            Assert.False(secondRow.ShowLog);
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    private static QueueItem AddFile(ImportQueue queue, string folder, string name)
    {
        var video = new ScannedVideo(Path.Combine(folder, name), 10, 0, "video/mp4", [], null, null, null,
            new ImportMetadata { FallbackTitle = name }, []);
        var item = QueueItem.For(video, "batch", "channel", DateTimeOffset.UtcNow);
        queue.Add([item]);
        return item;
    }

    private static void AddLine(QueueItem item, string code, string text, params string[] args) =>
        item.Log.Add(new LogLine(DateTimeOffset.UtcNow, LogLevel.Info, text, code, args));

    private sealed class DiagnosticApi() : ImportApiClient(new Uri("https://admin.example"), _ => Task.FromResult<string?>(null))
    {
        public DiagnosticUpload? Sent { get; private set; }

        public override Task<DiagnosticUploadResult> UploadDiagnosticAsync(DiagnosticUpload upload, CancellationToken ct = default)
        {
            Sent = upload;
            return Task.FromResult(new DiagnosticUploadResult("ERR-AAAA-BBBB", 0, 0, upload.EntryCount));
        }
    }
}
