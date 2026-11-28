using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.VisualImporterUno.Shell;

namespace AlUmmahNow.VisualImporterUno.ViewModels;

/// <summary>The open inline log and the actions that use the full retained history of a file.</summary>
internal sealed class ImportQueueLogs(ImportQueue queue, ImportApiClient api, IReadOnlyList<QueueRow> rows)
{
    public void Toggle(QueueRow row)
    {
        if (row.ShowLog)
        {
            row.ShowLog = false;
            return;
        }

        if (rows.FirstOrDefault(other => other.ShowLog) is { } open) open.ShowLog = false;
        Refresh(row);
        row.ShowLog = true;
    }

    public void Refresh(QueueRow row) => row.SetLog(queue.LogLines(row.Id));

    public IReadOnlyList<LogEntry> History(QueueRow row)
    {
        var lines = queue.LogLines(row.Id);
        var showDate = Loc.LogSpansDays(lines);
        return lines.Select(line => LogEntry.From(line, showDate)).ToArray();
    }

    /// <summary>The file's log as plain text for a bug report: the file, then one line per entry.</summary>
    public string CopyText(QueueRow row) => FormatLog(row.FileName, queue.LogLines(row.Id));

    internal static string FormatLog(string fileName, IReadOnlyList<LogLine> lines)
    {
        var showDate = Loc.LogSpansDays(lines);
        return fileName + "\n" + string.Join("\n", lines.Select(l => $"{Loc.LogTime(l.At, showDate, forDisplay: false)}  {BulkImportViewModel.LogText(l).Replace("\n", " — ")}"));
    }

    /// <summary>Scrubs and uploads this file's diagnostic log on demand; returns the reference on success.</summary>
    public async Task<string?> SendDiagnosticAsync(QueueRow row)
    {
        if (row.SendingLog) return null;
        var item = queue.Items.FirstOrDefault(i => i.Id == row.Id);
        if (item is null) return null;
        var lines = queue.LogLines(item);
        if (lines.Count == 0)
        {
            row.DiagnosticStatus = Loc.Get("Import_LogSendEmpty");
            return null;
        }
        row.SendingLog = true;
        row.DiagnosticStatus = Loc.Get("Import_LogSending");
        try
        {
            var existingRef = lines.LastOrDefault(l => l.Code == "failed" && l.Args is { Length: > 3 } a && !string.IsNullOrWhiteSpace(a[3]))?.Args?[3];
            var upload = DiagnosticLog.Build(item, ImportWorkspace.Release, existingRef, lines);
            var result = await api.UploadDiagnosticAsync(upload);
            row.DiagnosticStatus = Loc.Format("Import_LogSentOnly", result.Ref);
            return result.Ref;
        }
        catch
        {
            row.DiagnosticStatus = Loc.Get("Import_LogSendFailed");
            return null;
        }
        finally
        {
            row.SendingLog = false;
        }
    }
}
