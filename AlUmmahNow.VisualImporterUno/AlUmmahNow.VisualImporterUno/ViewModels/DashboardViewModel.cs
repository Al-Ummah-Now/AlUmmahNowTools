using System.Collections.ObjectModel;
using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.ToolsCore.Import.Folders;
using AlUmmahNow.VisualImporterUno.Shell;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Dispatching;

namespace AlUmmahNow.VisualImporterUno.ViewModels;

/// <summary>Something on the dashboard that needs a person: a channel folder, or the files added by hand for a channel (no folder).</summary>
public sealed record DashboardProblem(string? PairId, string Title, string Folder, string Text, bool GoesOn, string? ChannelId = null)
{
    public bool HasFolder => Folder.Length > 0;
    public bool Stops => !GoesOn;
    public string ShowName => Loc.Format("Dashboard_ShowName", Title);
}

/// <summary>The dashboard's figures and problems: the channel folders', and what failed of the files added by hand.</summary>
public sealed partial class DashboardViewModel : ObservableObject
{
    private readonly ImportWorkspace _workspace;
    private readonly Follower<Figures> _follower;
    private bool _attached;

    internal sealed record Figures(IReadOnlyList<FolderPairView> Pairs, IReadOnlyList<FailedByHand> ByHand);

    /// <summary>Files added by hand for one channel that could not be uploaded.</summary>
    /// <param name="Name">Null: not known yet, an older app saved the channel's id alone</param>
    internal sealed record FailedByHand(string ChannelId, string? Name, int Files);

    public DashboardViewModel() : this(ImportWorkspace.Current, App.Current?.MainWindow?.DispatcherQueue ?? DispatcherQueue.GetForCurrentThread())
    {
    }

    internal DashboardViewModel(ImportWorkspace workspace, DispatcherQueue? dispatcher)
    {
        _workspace = workspace;
        _follower = new(Read, figures => { if (_attached || dispatcher is null) Show(figures); }, dispatcher is null ? null : show => dispatcher.TryEnqueue(() => show()));
        Show(Read());
    }

    public ObservableCollection<DashboardProblem> Problems { get; } = new();

    [ObservableProperty] private string _working = "";
    [ObservableProperty] private string _workingCaption = "";
    [ObservableProperty] private string _uploaded = "";
    [ObservableProperty] private string _waiting = "";
    [ObservableProperty] private string _needsYou = "";
    /// <summary>Stands where the two counts will be, until one folder is compared with its channel.</summary>
    [ObservableProperty] private string _countsText = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoProblems))]
    private bool _hasProblems;

    public bool HasNoProblems => !HasProblems;

    public void Attach()
    {
        if (_attached) return;
        _attached = true;
        _namesAsked.Clear();
        if (_workspace.Folders is { } folders) folders.Changed += OnChanged;
        _workspace.Queue.Changed += OnChanged;
        _follower.Changed();
    }

    public void Detach()
    {
        if (!_attached) return;
        _attached = false;
        if (_workspace.Folders is { } folders) folders.Changed -= OnChanged;
        _workspace.Queue.Changed -= OnChanged;
    }

    private void OnChanged(string? id) => _follower.Changed();

    private Figures Read() => _workspace.IsDemo
        ? new(DemoFolders.Snapshots(new HashSet<string>()).Select(s => s.View).ToList(), DemoQueue.On ? FailedOf(_workspace) : [])
        : new(_workspace.Folders?.Pairs() ?? [], FailedOf(_workspace));

    private readonly HashSet<string> _namesAsked = new(StringComparer.Ordinal);

    /// <summary>Once for each channel at every visit.</summary>
    private async Task AskNamesAsync(IReadOnlyList<FailedByHand> failed)
    {
        var unnamed = failed.Where(channel => channel is { Name: null, ChannelId.Length: > 0 } && _namesAsked.Add(channel.ChannelId)).Select(channel => channel.ChannelId).ToArray();
        if (unnamed.Length == 0) return;
        await _workspace.AskChannelNamesAsync(unnamed);
        if (_attached) _follower.Changed();
    }

    internal static IReadOnlyList<FailedByHand> FailedOf(ImportWorkspace workspace)
    {
        var items = workspace.Queue.Items;
        var failed = items.Where(i => i.PairId is null && i.Phase == ItemPhase.Failed).GroupBy(i => i.ChannelId).ToList();
        if (failed.Count == 0) return [];
        var names = workspace.ChannelNames.Read(items, workspace.QueueFolders, workspace.Queue.Holds);
        return failed.Select(files => new FailedByHand(files.Key, names.GetValueOrDefault(files.Key), files.Count())).ToList();
    }

    internal void Show(Figures figures)
    {
        if (_attached) _ = AskNamesAsync(figures.ByHand);
        var pairs = figures.Pairs;
        var working = pairs.Count(p => !p.Pair.Paused && p.Problem == FolderProblem.None);
        // Without a folder there is nothing to count: «٠» is a small dot and reads as a placeholder
        Working = pairs.Count == 0 ? "–" : Loc.Number(working);
        WorkingCaption = pairs.Count == 0 ? Loc.Get("Dashboard_FoldersNone")
            : working == pairs.Count ? Loc.Get("Dashboard_FoldersCaption") : Loc.Format("Dashboard_FoldersOf", working, pairs.Count);
        // Only folders whose first check has compared them with their channel say something about it
        var known = pairs.Where(p => p.CountsKnown).ToList();
        string Sum(Func<FolderPairView, long> count) => pairs.Count == 0 ? "–" : known.Count > 0 ? Loc.Number(known.Sum(count)) : "";
        (Uploaded, Waiting) = (Sum(p => p.Uploaded), Sum(p => p.Waiting));
        CountsText = pairs.Count == 0 || known.Count > 0 ? "" : FolderWords.NoCounts(pairs.FirstOrDefault(p => !p.Pair.Paused && p.Problem == FolderProblem.None) ?? pairs[0]);

        var problems = pairs.Where(p => !p.Pair.Paused && p.Problem != FolderProblem.None || p.Failed > 0 || p.ToDecide > 0).Select(ProblemOf).ToList();
        problems.AddRange(figures.ByHand.Select(channel =>
            new DashboardProblem(null, channel.Name ?? Loc.Get("Queue_NoName"), "", Loc.Get("Import_FromHand") + "\n" + Loc.Format("Dashboard_ProblemFailed", channel.Files), GoesOn: false, channel.ChannelId)));
        NeedsYou = Loc.Number(pairs.Sum(p => (long)p.Failed + p.ToDecide + (!p.Pair.Paused && FolderAlerts.Stopped(p) ? 1 : 0)) + figures.ByHand.Sum(channel => channel.Files));
        HasProblems = problems.Count > 0;
        if (problems.SequenceEqual(Problems)) return;
        Problems.Clear();
        foreach (var problem in problems) Problems.Add(problem);
    }

    private static DashboardProblem ProblemOf(FolderPairView view)
    {
        var lines = new List<string>();
        if (!view.Pair.Paused && view.Problem != FolderProblem.None) lines.Add(Loc.KeepLastWords(Loc.Get("Folders_Problem_" + view.Problem)));
        if (view.Failed > 0) lines.Add(Loc.Format("Dashboard_ProblemFailed", view.Failed));
        if (view.ToDecide > 0) lines.Add(Loc.Format("Dashboard_ProblemDecide", view.ToDecide));
        return new(view.Pair.Id, view.Pair.Channel?.LocalizedName ?? "", view.Pair.Folder, string.Join("\n", lines),
            GoesOn: view.Failed == 0 && view.ToDecide == 0 && !FolderAlerts.Stopped(view));
    }
}
