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

/// <summary>Where files of the queue come from.</summary>
/// <param name="PairId">The channel folder; null: any, empty: added by hand</param>
public sealed record QueueSource(string? PairId, string Name, string Folder)
{
    public bool HasFolder => Folder.Length > 0;
    /// <summary>The list opens in a popup of its own, which doesn't take the page's direction.</summary>
    public Microsoft.UI.Xaml.FlowDirection Direction => Shell.Loc.IsArabic ? Microsoft.UI.Xaml.FlowDirection.RightToLeft : Microsoft.UI.Xaml.FlowDirection.LeftToRight;
    // What a combo box says and is searched by
    public override string ToString() => Name;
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
