using AlUmmahNow.ToolsCore.Import.Folders;
using AlUmmahNow.VisualImporterUno.ViewModels;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>Says once that a channel folder needs a person: it stopped, a video of it failed for good, or something waits for an answer. Each video that waits for a title is said, once: it does not go up.</summary>
internal sealed class FolderAlerts
{
    private readonly Dictionary<string, (bool Stopped, bool Failed, bool Decide)> _known = new();
    private readonly Dictionary<string, HashSet<long>> _titles = new();

    /// <summary>What to say now. The app has just opened: what already waited is on the pages, and only a folder that stopped is said.</summary>
    public IReadOnlyList<string> News(IReadOnlyList<FolderPairView> pairs)
    {
        var news = new List<string>();
        foreach (var gone in _known.Keys.Except(pairs.Select(p => p.Pair.Id)).ToList())
        {
            _known.Remove(gone);
            _titles.Remove(gone);
        }
        foreach (var view in pairs)
        {
            var first = !_known.TryGetValue(view.Pair.Id, out var before);
            var now = (Stopped: Stopped(view), Failed: view.Failed > 0, Decide: view.ToDecide > view.AskedTitles.Count);
            _known[view.Pair.Id] = now;
            // One that changes, or is compared again, is not counted for a while: it is still the same video
            if (!_titles.TryGetValue(view.Pair.Id, out var said)) _titles[view.Pair.Id] = said = [];
            var more = view.AskedTitles.Count(said.Add) > 0;
            if (view.Pair.Paused) continue;
            var lines = new List<string>();
            if (now.Stopped && !before.Stopped) lines.Add(Loc.Get("Folders_Problem_" + view.Problem));
            if (now.Failed && !before.Failed && !first) lines.Add(Loc.Format("Dashboard_ProblemFailed", view.Failed));
            if ((now.Decide && !before.Decide || more) && !first) lines.Add(Loc.Format("Dashboard_ProblemDecide", view.ToDecide));
            if (lines.Count > 0) news.Add(string.Join("\n", [view.Pair.Channel?.LocalizedName ?? "", view.Pair.Folder, .. lines]));
        }
        return news;
    }

    /// <summary>It does not go on without a person.</summary>
    public static bool Stopped(FolderPairView view) => view.Problem != FolderProblem.None && !FolderPairs.Heals(view.Problem);
}
