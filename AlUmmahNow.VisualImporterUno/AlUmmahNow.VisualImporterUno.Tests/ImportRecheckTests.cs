using AlUmmahNow.ToolsCore;
using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.VisualImporterUno.Shell;
using AlUmmahNow.VisualImporterUno.ViewModels;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

[Collection("CultureSensitive")]
public class ImportRecheckTests
{
    [Fact]
    public async Task The_demo_queue_offers_row_and_toolbar_rechecks_for_its_server_polls()
    {
        var shell = new ShellState(Path.Combine(Path.GetTempPath(), "unused.json"), new ShellDemo(new ToolsPreferences(), "staff"));
        using var session = shell.Session;
        using var workspace = new ImportWorkspace(shell);
        using var view = new BulkImportViewModel(shell, workspace, dispatcher: null);
        var queue = workspace.Queue;
        var eligible = view.QueueRows.Where(r => r.CanRecheck).ToArray();
        Assert.Equal(new[] { ImportStepKind.Check, ImportStepKind.Translate },
            eligible.Select(r => queue.Find(r.Id)!.CurrentStep!.Kind));
        Assert.True(view.CanRecheckAll);

        var first = eligible[0];
        var second = eligible[1];
        view.Recheck(first);
        Assert.Null(queue.Find(first.Id)!.NextAttemptAt);
        Assert.NotNull(queue.Find(second.Id)!.NextAttemptAt);
        await view.RecheckAllCommand.ExecuteAsync(null);
        Assert.Null(queue.Find(second.Id)!.NextAttemptAt);
        foreach (var item in queue.Items)
            Assert.Equal(item.CanRecheck ? 1 : 0, item.Log.Count(l => l.Code == "recheck"));

        view.Pause(first);
        Assert.False(first.CanRecheck);
        Assert.True(view.CanRecheckAll);
        view.Pause(second);
        Assert.False(second.CanRecheck);
        Assert.False(view.CanRecheckAll);
        view.Resume(first);
        Assert.True(first.CanRecheck);
        Assert.True(view.CanRecheckAll);
    }
}
