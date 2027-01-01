using AlUmmahNow.ToolsCore.Import;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;

namespace AlUmmahNow.VisualImporterUno.ViewModels;

/// <summary>The files of the queue that belong together in its filter.</summary>
public enum QueueGroup
{
    All,
    /// <summary>The video, its captions or something else of the file stopped: it goes on only once somebody does something</summary>
    NeedsYou,
    InProgress,
    Finished,
}

/// <summary>An entry of one of the queue's two boxes, with how many files it has.</summary>
public abstract partial class QueueChoice : ObservableObject
{
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _detail = "";

    // The list opens in a popup of its own, outside the page's direction
    public FlowDirection Direction => Shell.Loc.IsArabic ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;

    // What a combo box says and is searched by
    public override string ToString() => Name;
}

/// <summary>A channel with files in the queue.</summary>
/// <param name="channelId">Null: all channels</param>
public sealed class QueueChannel(string? channelId) : QueueChoice
{
    public string? ChannelId { get; } = channelId;
}

/// <summary>Where files of the queue come from.</summary>
/// <param name="pairId">The channel folder; null: any, empty: added by hand</param>
public sealed class QueueSource(string? pairId, string folder) : QueueChoice
{
    public string? PairId { get; } = pairId;
    public string Folder { get; } = folder;
    public bool HasFolder => Folder.Length > 0;
}

/// <summary>New uploads that somebody paused, on the page with their own Resume.</summary>
public sealed partial class QueuePause(QueueHold hold, string folder) : ObservableObject
{
    public QueueHold Hold { get; } = hold;
    public string Folder { get; } = folder;
    public bool HasFolder => Folder.Length > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(ResumeName))]
    private string _name = "";

    /// <summary>How many files wait for it.</summary>
    [ObservableProperty] private string _waiting = "";

    public string Title => Shell.Loc.Format("Queue_PausedName", Name);
    public string ResumeName => Shell.Loc.Format("Queue_ResumeNewFor", Name);
}

public static class QueueGroups
{
    /// <summary>What an arrow key chooses from here, round the ends; null for any other key. Left and Right follow the page's direction.</summary>
    public static QueueGroup? Arrow(this QueueGroup from, Windows.System.VirtualKey key, bool rightToLeft)
    {
        var step = key switch
        {
            Windows.System.VirtualKey.Down => 1,
            Windows.System.VirtualKey.Up => -1,
            Windows.System.VirtualKey.Right => rightToLeft ? -1 : 1,
            Windows.System.VirtualKey.Left => rightToLeft ? 1 : -1,
            _ => 0,
        };
        if (step == 0) return null;
        var count = Enum.GetValues<QueueGroup>().Length;
        return (QueueGroup)(((int)from + step + count) % count);
    }
}
