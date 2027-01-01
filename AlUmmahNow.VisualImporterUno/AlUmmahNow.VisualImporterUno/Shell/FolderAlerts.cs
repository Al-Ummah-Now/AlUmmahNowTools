using AlUmmahNow.ToolsCore.Import.Folders;
using AlUmmahNow.VisualImporterUno.ViewModels;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>Says once that a channel folder needs a person: it stopped, a video of it failed for good, or something waits for an answer. Each further video that waits for a title is said too: it does not go up.</summary>
internal sealed class FolderAlerts
{
    private readonly Dictionary<string, (bool Stopped, bool Failed, bool Decide, int Titles)> _known = new();

    /// <summary>What to say now. The app has just opened: what already waited is on the pages, and only a folder that stopped is said.</summary>
    public IReadOnlyList<string> News(IReadOnlyList<FolderPairView> pairs)
    {
        var news = new List<string>();
        foreach (var gone in _known.Keys.Except(pairs.Select(p => p.Pair.Id)).ToList()) _known.Remove(gone);
        foreach (var view in pairs)
        {
            var first = !_known.TryGetValue(view.Pair.Id, out var before);
            var now = (Stopped: Stopped(view), Failed: view.Failed > 0, Decide: view.ToDecide > 0, Titles: view.AskedTitles);
            _known[view.Pair.Id] = now;
            if (view.Pair.Paused) continue;
            var lines = new List<string>();
            if (now.Stopped && !before.Stopped) lines.Add(Loc.Get("Folders_Problem_" + view.Problem));
            if (now.Failed && !before.Failed && !first) lines.Add(Loc.Format("Dashboard_ProblemFailed", view.Failed));
            if ((now.Decide && !before.Decide || now.Titles > before.Titles) && !first) lines.Add(Loc.Format("Dashboard_ProblemDecide", view.ToDecide));
            if (lines.Count > 0) news.Add(string.Join("\n", [view.Pair.Channel?.LocalizedName ?? "", view.Pair.Folder, .. lines]));
        }
        return news;
    }

    /// <summary>It does not go on without a person.</summary>
    public static bool Stopped(FolderPairView view) => view.Problem != FolderProblem.None && !FolderPairs.Heals(view.Problem);
}
